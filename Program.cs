using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fleck;
using PCSC;
using PCSC.Monitoring;

namespace NfcBridgeAgent
{
    class Program
    {
        private static readonly ConcurrentBag<IWebSocketConnection> Clients = new ConcurrentBag<IWebSocketConnection>();
        private static readonly ConcurrentDictionary<string, DateTime> ScanDebounceCache = new ConcurrentDictionary<string, DateTime>();
        private static readonly ConcurrentDictionary<string, string> ReaderLastUid = new ConcurrentDictionary<string, string>();
        private static readonly TimeSpan DebounceDuration = TimeSpan.FromSeconds(3);

        /** Last tag read — used to log whether each physical band has a unique UID. */
        private static string? _lastDiagUid;
        private static string? _lastDiagPrinted;
        private static int _diagScanCount;

        private static readonly IContextFactory ContextFactory = PCSC.ContextFactory.Instance;
        private static SCardMonitor? _monitor;
        private static List<string> _activeReaders = new List<string>();
        private static readonly object MonitorLock = new object();

        static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.Title = "BigSports Standalone NFC Bridge Agent";

            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("==================================================================");
            Console.WriteLine("          BIGSPORTS ENTERPRISE STANDALONE NFC BRIDGE AGENT       ");
            Console.WriteLine("==================================================================");
            Console.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine($"[System] Starting local server at {DateTime.Now}");

            // 1. Start WebSocket Server on Port 9000
            FleckLog.Level = LogLevel.Error;
            var server = new WebSocketServer("ws://0.0.0.0:9000");
            
            try
            {
                server.Start(socket =>
                {
                    socket.OnOpen = () =>
                    {
                        Clients.Add(socket);
                        LogInfo($"[Socket] Client browser connected: {socket.ConnectionInfo.Id}");
                        
                        // Send connection established payload in the format expected by React CRM
                        var initPayload = new
                        {
                            @event = "connection_established",
                            clientId = socket.ConnectionInfo.Id.ToString(),
                            readers = GetConnectedReadersList(),
                            currentCard = (object?)null
                        };
                        socket.Send(JsonSerializer.Serialize(initPayload));
                    };

                    socket.OnClose = () =>
                    {
                        var updatedList = Clients.Where(c => c != socket).ToList();
                        Clients.Clear();
                        foreach (var c in updatedList) Clients.Add(c);
                        LogInfo($"[Socket] Client browser disconnected: {socket.ConnectionInfo.Id}");
                    };

                    socket.OnError = (ex) =>
                    {
                        LogError($"[Socket] Error on client {socket.ConnectionInfo.Id}: {ex.Message}");
                    };
                });

                LogSuccess("[Server] WebSocket Server successfully running on ws://localhost:9000");
            }
            catch (Exception ex)
            {
                LogError($"[Server] Failed to start WebSocket Server: {ex.Message}");
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[Error] Please verify that no other service is occupying port 9000.");
                Console.ResetColor();
                return;
            }

            // 2. Start PC/SC Reader Connection and Hotplug Monitoring Loop
            var cancellationTokenSource = new CancellationTokenSource();
            var monitorTask = Task.Run(() => ReaderPollingLoop(cancellationTokenSource.Token));

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("[System] Listening for USB NFC Smartcard Readers via Windows PC/SC...");
            Console.WriteLine("[System] Ready! Keep this window open. Press Ctrl+C to stop.");
            Console.ResetColor();

            // Handle Ctrl+C gracefully
            Console.CancelKeyPress += (sender, e) =>
            {
                e.Cancel = true;
                cancellationTokenSource.Cancel();
                LogInfo("[System] Stopping NFC Bridge Agent...");
                Environment.Exit(0);
            };

            // Keep main thread alive
            await Task.Delay(-1);
        }

        // --- PC/SC Smartcard Reader Management and Auto-Reconnect Polling ---
        private static async Task ReaderPollingLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using (var context = ContextFactory.Establish(SCardScope.System))
                    {
                        var readersFound = context.GetReaders().ToList();

                        // Detect readers plugged in or unplugged
                        bool listChanged = false;
                        lock (MonitorLock)
                        {
                            if (readersFound.Count != _activeReaders.Count || !readersFound.All(_activeReaders.Contains))
                            {
                                listChanged = true;
                                _activeReaders = readersFound;
                            }
                        }

                        if (listChanged)
                        {
                            LogWarning($"[Hardware] NFC Reader list changed! Found: {string.Join(", ", readersFound)}");
                            SetupReaderMonitor(readersFound);
                            
                            // Broadcast reader list change to browser clients
                            Broadcast(new
                            {
                                @event = "readers_list",
                                readers = GetConnectedReadersList()
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogError($"[Hardware] Error polling card readers: {ex.Message}");
                }

                // Poll every 2 seconds for reader hot-plugging
                await Task.Delay(2000, token);
            }
        }

        private static void SetupReaderMonitor(List<string> readers)
        {
            lock (MonitorLock)
            {
                // Clean up previous monitor
                if (_monitor != null)
                {
                    _monitor.CardInserted -= OnCardInserted;
                    _monitor.CardRemoved -= OnCardRemoved;
                    _monitor.Dispose();
                    _monitor = null;
                }

                if (readers.Count == 0)
                {
                    LogWarning("[Hardware] No smart card readers connected.");
                    return;
                }

                // Initialize standard PCSC SCardMonitor for hotplugged readers
                _monitor = new SCardMonitor(ContextFactory, SCardScope.System);
                _monitor.CardInserted += OnCardInserted;
                _monitor.CardRemoved += OnCardRemoved;
                _monitor.Start(readers.ToArray());

                LogSuccess($"[Hardware] Monitoring NFC card reader: {string.Join(", ", readers)}");
            }
        }

        // --- Low-Level Smartcard UID Read using Get UID APDU (FF CA 00 00 00) ---
        private static void OnCardInserted(object sender, CardStatusEventArgs e)
        {
            Task.Run(() =>
            {
                string readerName = e.ReaderName;
                LogInfo($"[NFC] Band placed on reader: {readerName}");

                try
                {
                    using (var context = ContextFactory.Establish(SCardScope.System))
                    using (var reader = new SCardReader(context))
                    {
                        var sc = reader.Connect(readerName, SCardShareMode.Shared, SCardProtocol.Any);
                        if (sc != SCardError.Success)
                        {
                            LogError($"[NFC] Failed to connect to card in reader {readerName}: {sc}");
                            return;
                        }

                        // APDU Command: Get UID command (FF CA 00 00 00)
                        var apdu = new byte[] { 0xFF, 0xCA, 0x00, 0x00, 0x00 };
                        LogInfo($"[NFC] Transmitting APDU Command: {BitConverter.ToString(apdu)}");

                        var receiveBuffer = new byte[256];
                        var receivePci = new SCardPCI();
                        int receiveBufferLength = receiveBuffer.Length;

                        var scardError = reader.Transmit(
                            SCardPCI.GetPci(reader.ActiveProtocol),
                            apdu,
                            apdu.Length,
                            receivePci,
                            receiveBuffer,
                            ref receiveBufferLength);

                        if (scardError != SCardError.Success)
                        {
                            LogError($"[NFC] APDU Transmit Failed: {scardError}");
                            return;
                        }

                        // Log complete raw response bytes
                        byte[] rawResponse = new byte[receiveBufferLength];
                        Array.Copy(receiveBuffer, rawResponse, receiveBufferLength);
                        string rawHex = BitConverter.ToString(rawResponse);
                        LogInfo($"[NFC] Received raw bytes (Length={receiveBufferLength}): {rawHex}");

                        // Last 2 bytes in receiveBuffer represent status bytes (SW1, SW2, e.g. 90 00 for success)
                        if (receiveBufferLength >= 2)
                        {
                            byte sw1 = receiveBuffer[receiveBufferLength - 2];
                            byte sw2 = receiveBuffer[receiveBufferLength - 1];
                            LogInfo($"[NFC] Card Status Bytes (SW1 SW2): {sw1:X2} {sw2:X2} ({(sw1 == 0x90 && sw2 == 0x00 ? "Success" : "Warning/Error")})");

                            var uidBytes = new byte[receiveBufferLength - 2];
                            Array.Copy(receiveBuffer, uidBytes, uidBytes.Length);
                            string uid = BitConverter.ToString(uidBytes).Replace("-", "").ToUpper();

                            // Validate UID format
                            if (uid.Length < 4) return;

                            ReaderLastUid[readerName] = uid;
                            LogBandDiagDetail(uid, null, rawHex, "uid_read");

                            // Fast NDEF read BEFORE broadcast (live only on insert — no stale cache)
                            string? livePrinted = NfcTagReader.TryReadPrintedNumber(
                                reader, receivePci, uid, fastOnly: true);
                            string? cachedPrinted = string.IsNullOrEmpty(livePrinted)
                                ? NfcTagReader.GetCachedPrintedNumber(uid)
                                : null;
                            if (!string.IsNullOrEmpty(cachedPrinted))
                            {
                                LogInfo($"[NDEF] Cached printed number for UID {uid}: {cachedPrinted} (deferred to card_updated)");
                            }

                            string? printedNumber = livePrinted;
                            if (!string.IsNullOrEmpty(livePrinted))
                            {
                                LogBandDiagDetail(uid, livePrinted, rawHex, "after_fast_ndef");
                            }

                            var now = DateTime.UtcNow;
                            bool shouldBroadcastInsert = true;
                            if (ScanDebounceCache.TryGetValue(uid, out var lastInsertTime))
                            {
                                if (now - lastInsertTime < DebounceDuration)
                                {
                                    shouldBroadcastInsert = false;
                                    LogWarning($"[NFC] Skipping duplicate card_inserted for UID: {uid}");
                                }
                            }

                            string displayForInsert = !string.IsNullOrEmpty(livePrinted)
                                ? livePrinted
                                : uid;

                            if (shouldBroadcastInsert)
                            {
                                ScanDebounceCache[uid] = now;
                                LogSuccess($"[NFC] SUCCESS! Wristband Tag Scanned UID: {uid}");
                                if (!string.IsNullOrEmpty(livePrinted))
                                {
                                    LogSuccess($"[NDEF] Printed band number (live): {livePrinted}");
                                }

                                var insertPayload = new
                                {
                                    @event = "card_inserted",
                                    card = new
                                    {
                                        uid = uid,
                                        displayNumber = displayForInsert,
                                        printedNumber = livePrinted,
                                        rawResponse = rawHex.Replace("-", "").ToUpper(),
                                        sw1 = sw1.ToString("X2"),
                                        sw2 = sw2.ToString("X2"),
                                        blocks = new Dictionary<string, string>(),
                                        reader = readerName,
                                        type = "NFC Smartcard Tag"
                                    }
                                };
                                LogInfo(string.IsNullOrEmpty(livePrinted)
                                    ? $"[NFC] Broadcasting card_inserted (UID only): {uid}"
                                    : $"[NFC] Broadcasting card_inserted (UID + live printed): {livePrinted}");
                                LogBandDiagComplete(uid, livePrinted, rawHex);
                                Broadcast(insertPayload);
                            }

                            if (string.IsNullOrEmpty(printedNumber))
                            {
                                printedNumber = NfcTagReader.TryReadPrintedNumber(
                                    reader, receivePci, uid, fastOnly: false);
                                if (!string.IsNullOrEmpty(printedNumber))
                                {
                                    LogSuccess($"[NDEF] Printed band number (full read): {printedNumber}");
                                    BroadcastCardUpdated(uid, printedNumber, rawHex, sw1, sw2, readerName, new Dictionary<string, string>());
                                }
                                else if (!string.IsNullOrEmpty(cachedPrinted))
                                {
                                    LogInfo($"[NDEF] Broadcasting cached printed number: {cachedPrinted}");
                                    BroadcastCardUpdated(uid, cachedPrinted, rawHex, sw1, sw2, readerName, new Dictionary<string, string>());
                                    printedNumber = cachedPrinted;
                                }
                                else
                                {
                                    LogWarning("[NDEF] No printed number found in tag memory.");
                                }
                            }

                            var cardBlocks = new Dictionary<string, string>();
                            if (string.IsNullOrEmpty(printedNumber))
                            {
                            LogInfo("[NFC] --- Attempting to dump Card Memory Blocks ---");

                            for (byte blockNum = 0; blockNum < 40; blockNum++)
                            {
                                var readApdu = new byte[] { 0xFF, 0xB0, 0x00, blockNum, 0x10 }; // Try reading 16 bytes (standard block)
                                var blockBuffer = new byte[256];
                                int blockBufferLength = blockBuffer.Length;

                                var readError = reader.Transmit(
                                    SCardPCI.GetPci(reader.ActiveProtocol),
                                    readApdu,
                                    readApdu.Length,
                                    receivePci,
                                    blockBuffer,
                                    ref blockBufferLength);

                                // If 16 bytes fail, try 4 bytes (for NTAG/Ultralight pages)
                                if (readError != SCardError.Success || blockBufferLength < 2 || blockBuffer[blockBufferLength - 2] != 0x90)
                                {
                                    readApdu = new byte[] { 0xFF, 0xB0, 0x00, blockNum, 0x04 }; // Read 4 bytes
                                    blockBufferLength = blockBuffer.Length;
                                    readError = reader.Transmit(
                                        SCardPCI.GetPci(reader.ActiveProtocol),
                                        readApdu,
                                        readApdu.Length,
                                        receivePci,
                                        blockBuffer,
                                        ref blockBufferLength);
                                }

                                if (readError == SCardError.Success && blockBufferLength >= 2)
                                {
                                    byte sw1_b = blockBuffer[blockBufferLength - 2];
                                    byte sw2_b = blockBuffer[blockBufferLength - 1];

                                    if (sw1_b == 0x90 && sw2_b == 0x00)
                                    {
                                        int dataLen = blockBufferLength - 2;
                                        byte[] dataBytes = new byte[dataLen];
                                        Array.Copy(blockBuffer, dataBytes, dataLen);

                                        string hexData = BitConverter.ToString(dataBytes).Replace("-", "").ToUpper();

                                        // Printable characters representation
                                        char[] asciiChars = new char[dataLen];
                                        for (int idx = 0; idx < dataLen; idx++)
                                        {
                                            byte b = dataBytes[idx];
                                            asciiChars[idx] = (b >= 32 && b <= 126) ? (char)b : '.';
                                        }
                                        string asciiData = new string(asciiChars);

                                        cardBlocks[$"Block_{blockNum:D2}"] = hexData;
                                        LogInfo($"[NFC]   Block {blockNum:D2} (Hex): {hexData} | ASCII: {asciiData}");
                                    }
                                }
                            }
                            LogInfo("[NFC] --- Block Dump Completed ---");

                                printedNumber = NfcTagReader.TryReadPrintedNumber(
                                    reader, receivePci, uid, fastOnly: false);
                                if (!string.IsNullOrEmpty(printedNumber))
                                {
                                    LogSuccess($"[NDEF] Printed band number (retry after dump): {printedNumber}");
                                    BroadcastCardUpdated(uid, printedNumber, rawHex, sw1, sw2, readerName, cardBlocks);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogError($"[NFC] Error handling card insertion: {ex.Message}");
                }
            });
        }

        private static void OnCardRemoved(object sender, CardStatusEventArgs e)
        {
            string readerName = e.ReaderName;
            LogInfo($"[NFC] Band removed from reader: {readerName}");

            ReaderLastUid.TryRemove(readerName, out var lastUid);

            Broadcast(new
            {
                @event = "card_removed",
                card = new
                {
                    uid = lastUid,
                    reader = readerName
                }
            });
        }

        // --- Helper Methods ---
        private static List<object> GetConnectedReadersList()
        {
            lock (MonitorLock)
            {
                return _activeReaders.Select(name => new
                {
                    name = name,
                    type = "USB CCID Smartcard Reader",
                    connected = true,
                    connectedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz")
                }).Cast<object>().ToList();
            }
        }

        private static void Broadcast(object data)
        {
            var json = JsonSerializer.Serialize(data);
            if (json.Contains("\"card_", StringComparison.Ordinal))
            {
                Console.ForegroundColor = ConsoleColor.DarkYellow;
                Console.WriteLine($"[Bridge Tx RAW] ({json.Length} chars)");
                Console.WriteLine(json);
                Console.ForegroundColor = ConsoleColor.Gray;
            }
            foreach (var client in Clients)
            {
                if (client.IsAvailable)
                {
                    client.Send(json);
                }
            }
        }

        private static void BroadcastCardUpdated(
            string uid,
            string printedNumber,
            string rawHex,
            byte sw1,
            byte sw2,
            string readerName,
            Dictionary<string, string> blocks)
        {
            Broadcast(new
            {
                @event = "card_updated",
                card = new
                {
                    uid = uid,
                    displayNumber = printedNumber,
                    printedNumber = printedNumber,
                    rawResponse = rawHex.Replace("-", "").ToUpper(),
                    sw1 = sw1.ToString("X2"),
                    sw2 = sw2.ToString("X2"),
                    blocks = blocks,
                    reader = readerName,
                    type = "NFC Smartcard Tag"
                }
            });
            LogBandDiagComplete(uid, printedNumber, rawHex);
            LogInfo($"[NFC] Broadcasting card_updated UID={uid} printed={printedNumber}");
        }

        /// <summary>Per-step detail during one card read (no cross-tag comparison).</summary>
        private static void LogBandDiagDetail(string uid, string? livePrinted, string rawApdu, string phase)
        {
            Console.ForegroundColor = ConsoleColor.DarkCyan;
            Console.WriteLine(
                $"[BandDiag] phase={phase} | UID={uid} | printed={livePrinted ?? "(none)"} | raw={rawApdu}");
            Console.ForegroundColor = ConsoleColor.Gray;
        }

        /// <summary>Compare this completed tag read to the previous tag (one row per physical band).</summary>
        private static void LogBandDiagComplete(string uid, string? livePrinted, string rawApdu)
        {
            _diagScanCount++;
            bool sameUidAsPrevious = !string.IsNullOrEmpty(_lastDiagUid)
                && string.Equals(_lastDiagUid, uid, StringComparison.OrdinalIgnoreCase);
            bool samePrintedAsPrevious = !string.IsNullOrEmpty(_lastDiagPrinted)
                && !string.IsNullOrEmpty(livePrinted)
                && string.Equals(_lastDiagPrinted, livePrinted, StringComparison.Ordinal);

            Console.ForegroundColor = ConsoleColor.White;
            Console.WriteLine(
                $"[BandDiag #{_diagScanCount}] COMPLETE | UID={uid} | printed={livePrinted ?? "(none)"} | rawApdu={rawApdu.Replace("-", "").ToUpper()}");
            if (sameUidAsPrevious && !string.IsNullOrEmpty(livePrinted)
                && !string.Equals(_lastDiagPrinted, livePrinted, StringComparison.Ordinal))
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(
                    $"[BandDiag] ⚠ SAME hardware UID ({uid}) but printed changed: {_lastDiagPrinted} → {livePrinted}");
            }
            else if (sameUidAsPrevious)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[BandDiag] ⚠ SAME tag as previous scan (UID {uid}, printed {livePrinted ?? _lastDiagPrinted})");
            }
            else if (_lastDiagUid != null)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine(
                    $"[BandDiag] ✓ Different band — UID {_lastDiagUid} ({_lastDiagPrinted ?? "?"}) → {uid} ({livePrinted ?? "?"})");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[BandDiag] ✓ First tag in session: UID={uid} printed={livePrinted ?? "(none)"}");
            }
            if (!string.IsNullOrEmpty(livePrinted) && samePrintedAsPrevious && !sameUidAsPrevious)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(
                    $"[BandDiag] ⚠ SAME printed ({livePrinted}) on DIFFERENT UID — each band should have unique UID+printed pair");
            }
            Console.ForegroundColor = ConsoleColor.Gray;

            _lastDiagUid = uid;
            if (!string.IsNullOrEmpty(livePrinted))
            {
                _lastDiagPrinted = livePrinted;
            }
        }

        private static void LogInfo(string msg)
        {
            Console.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            Console.ResetColor();
        }

        private static void LogSuccess(string msg)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            Console.ResetColor();
        }

        private static void LogWarning(string msg)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            Console.ResetColor();
        }

        private static void LogError(string msg)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            Console.ResetColor();
        }

    }
}
