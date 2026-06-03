using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using PCSC;

namespace GamingCrmNfcService
{
    /// <summary>
    /// Reads NTAG / Ultralight user memory and extracts the printed band number (e.g. 79.796).
    /// </summary>
    internal static class NfcTagReader
    {
        /// <summary>Last known printed number per hardware UID (survives quick taps).</summary>
        private static readonly ConcurrentDictionary<string, string> PrintedByUid = new();

        private static readonly Regex DecimalBandPattern = new(
            @"\d+\.\d+",
            RegexOptions.Compiled);

        private static readonly Regex IntegerBandPattern = new(
            @"\b\d{4,8}\b",
            RegexOptions.Compiled);

        public static string? GetCachedPrintedNumber(string uidHex)
        {
            if (string.IsNullOrWhiteSpace(uidHex)) return null;
            return PrintedByUid.TryGetValue(uidHex.ToUpperInvariant(), out var printed) ? printed : null;
        }

        public static void CachePrintedNumber(string uidHex, string printed)
        {
            var clean = SanitizePrintedNumber(printed, uidHex);
            if (string.IsNullOrEmpty(clean)) return;
            PrintedByUid[uidHex.ToUpperInvariant()] = clean;
        }

        /// <param name="fastOnly">When true, read only the first NDEF pages (for quick taps).</param>
        public static string? TryReadPrintedNumber(
            SCardReader reader,
            SCardPCI pci,
            string uidHex,
            bool fastOnly = false)
        {
            var userMemory = ReadType2UserMemory(reader, pci, fastOnly);
            if (userMemory.Length == 0)
            {
                return null;
            }

            var fromNdef = ParseNdefPrintedNumber(userMemory);
            if (!string.IsNullOrWhiteSpace(fromNdef))
            {
                var sanitized = SanitizePrintedNumber(fromNdef, uidHex);
                if (!string.IsNullOrEmpty(sanitized))
                {
                    CachePrintedNumber(uidHex, sanitized);
                }
                return sanitized;
            }

            var fromAscii = ExtractPrintedNumberFromAscii(userMemory);
            var asciiSanitized = SanitizePrintedNumber(fromAscii, uidHex);
            if (!string.IsNullOrEmpty(asciiSanitized))
            {
                CachePrintedNumber(uidHex, asciiSanitized);
            }
            return asciiSanitized;
        }

        private static byte[] ReadType2UserMemory(SCardReader reader, SCardPCI pci, bool fastOnly)
        {
            var pages = new List<byte>();

            if (fastOnly)
            {
                var bulk = ReadBytes(reader, pci, 4, 32);
                if (bulk != null && bulk.Length > 0)
                {
                    return bulk;
                }
            }

            var ccPage = ReadPage(reader, pci, 3);
            byte maxPage = fastOnly ? (byte)12 : (byte)43;

            if (ccPage == null || ccPage.Length < 4 || ccPage[0] != 0xE1)
            {
                for (byte page = 4; page <= maxPage; page++)
                {
                    var chunk = ReadPage(reader, pci, page);
                    if (chunk == null) break;
                    pages.AddRange(chunk);
                }
                return pages.ToArray();
            }

            int ndefCapacityBytes = ccPage[2] * 8;
            if (ndefCapacityBytes <= 0) ndefCapacityBytes = 128;
            ndefCapacityBytes = Math.Min(ndefCapacityBytes, 888);

            int pageCount = (ndefCapacityBytes + 3) / 4;
            pageCount = Math.Min(pageCount, fastOnly ? 9 : 40);

            for (byte page = 4; page < 4 + pageCount; page++)
            {
                var chunk = ReadPage(reader, pci, page);
                if (chunk == null) break;
                pages.AddRange(chunk);
            }

            return pages.ToArray();
        }

        private static byte[]? ReadBytes(SCardReader reader, SCardPCI receivePci, byte startPage, byte length)
        {
            if (length == 0) return null;
            var apdu = new byte[] { 0xFF, 0xB0, 0x00, startPage, length };
            var buffer = new byte[512];
            int len = buffer.Length;
            var ioPci = SCardPCI.GetPci(reader.ActiveProtocol);
            var err = reader.Transmit(ioPci, apdu, apdu.Length, receivePci, buffer, ref len);
            if (err != SCardError.Success || len < 2) return null;
            if (buffer[len - 2] != 0x90 || buffer[len - 1] != 0x00) return null;
            int dataLen = len - 2;
            if (dataLen <= 0) return null;
            var data = new byte[dataLen];
            Array.Copy(buffer, data, dataLen);
            return data;
        }

        private static byte[]? ReadPage(SCardReader reader, SCardPCI receivePci, byte page)
        {
            return ReadBytes(reader, receivePci, page, 4);
        }

        private static string? ParseNdefPrintedNumber(byte[] memory)
        {
            for (int i = 0; i < memory.Length - 2; i++)
            {
                if (memory[i] != 0x03) continue;

                int length = memory[i + 1];
                int headerSize = 2;
                if (length == 0xFF)
                {
                    if (i + 4 > memory.Length) continue;
                    length = (memory[i + 2] << 8) | memory[i + 3];
                    headerSize = 4;
                }

                if (length <= 0 || i + headerSize + length > memory.Length) continue;

                var message = new byte[length];
                Array.Copy(memory, i + headerSize, message, 0, length);
                var text = ParseNdefMessageRecords(message);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }

            return null;
        }

        private static string? ParseNdefMessageRecords(byte[] message)
        {
            string? best = null;
            int index = 0;

            while (index < message.Length)
            {
                if (!TryParseNdefRecord(message, ref index, out var type, out var payload))
                {
                    break;
                }

                var candidate = ExtractFromNdefRecord(type, payload);
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    best = candidate;
                    if (candidate.Contains('.'))
                    {
                        return candidate;
                    }
                }
            }

            return best;
        }

        private static bool TryParseNdefRecord(
            byte[] message,
            ref int index,
            out string type,
            out byte[] payload)
        {
            type = string.Empty;
            payload = Array.Empty<byte>();

            if (index >= message.Length) return false;

            byte header = message[index++];
            bool sr = (header & 0x10) != 0;
            bool il = (header & 0x08) != 0;
            int tnf = header & 0x07;

            if (index >= message.Length) return false;
            int typeLength = message[index++];

            int payloadLength;
            if (sr)
            {
                if (index >= message.Length) return false;
                payloadLength = message[index++];
            }
            else
            {
                if (index + 4 > message.Length) return false;
                payloadLength =
                    (message[index] << 24) | (message[index + 1] << 16) |
                    (message[index + 2] << 8) | message[index + 3];
                index += 4;
            }

            int idLength = 0;
            if (il)
            {
                if (index >= message.Length) return false;
                idLength = message[index++];
            }

            if (index + typeLength > message.Length) return false;
            type = Encoding.ASCII.GetString(message, index, typeLength);
            index += typeLength;

            if (il)
            {
                index += idLength;
            }

            if (index + payloadLength > message.Length) return false;
            payload = new byte[payloadLength];
            Array.Copy(message, index, payload, 0, payloadLength);
            index += payloadLength;

            return tnf == 0x01;
        }

        private static string? ExtractFromNdefRecord(string type, byte[] payload)
        {
            if (payload.Length == 0) return null;

            if (type == "T")
            {
                byte status = payload[0];
                int langLength = status & 0x3F;
                bool utf16 = (status & 0x80) != 0;
                int textStart = 1 + langLength;
                int textLen = payload.Length - textStart;
                if (textLen <= 0) return null;
                var enc = utf16 ? Encoding.Unicode : Encoding.UTF8;
                return enc.GetString(payload, textStart, textLen);
            }

            if (type == "U")
            {
                return DecodeUriPayload(payload);
            }

            return null;
        }

        private static string? DecodeUriPayload(byte[] payload)
        {
            if (payload.Length == 0) return null;

            string[] prefixes =
            {
                string.Empty, "http://www.", "https://www.", "http://", "https://",
                "tel:", "mailto:", "ftp://anonymous:anonymous@", "ftp://ftp.",
                "ftps://", "sftp://", "smb://", "nfs://", "ftp://", "dav://",
                "news:", "telnet://", "imap:", "rtsp://", "urn:", "pop:",
                "sip:", "sips:", "tftp:", "btspp://", "btl2cap://", "btgoep://",
                "tcpobex://", "irdaobex://", "file://", "urn:epc:id:", "urn:epc:tag:",
                "urn:epc:pat:", "urn:epc:raw:", "urn:epc:", "urn:nfc:",
            };

            int prefixCode = payload[0];
            string prefix = prefixCode < prefixes.Length ? prefixes[prefixCode] : string.Empty;
            string body = Encoding.UTF8.GetString(payload, 1, payload.Length - 1);
            var full = prefix + body;

            var decimalMatch = DecimalBandPattern.Match(full);
            if (decimalMatch.Success) return decimalMatch.Value;

            return body.Trim();
        }

        private static string? ExtractPrintedNumberFromAscii(byte[] memory)
        {
            var sb = new StringBuilder();
            foreach (byte b in memory)
            {
                sb.Append(b >= 32 && b <= 126 ? (char)b : ' ');
            }

            var ascii = sb.ToString();

            var decimalMatch = DecimalBandPattern.Match(ascii);
            if (decimalMatch.Success)
            {
                return decimalMatch.Value;
            }

            foreach (Match m in IntegerBandPattern.Matches(ascii))
            {
                var val = m.Value;
                if (val.Length >= 5 && val.Length <= 8)
                {
                    return val;
                }
            }

            return null;
        }

        private static string? SanitizePrintedNumber(string? raw, string uidHex)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var trimmed = raw.Trim().TrimEnd('\0');
            if (trimmed.Length == 0) return null;

            var compact = trimmed.Replace(" ", "").Replace("-", "");
            if (string.Equals(compact, uidHex, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (Regex.IsMatch(trimmed, @"^[0-9A-Fa-f]+$") && trimmed.Length >= 12)
            {
                return null;
            }

            return trimmed;
        }
    }
}
