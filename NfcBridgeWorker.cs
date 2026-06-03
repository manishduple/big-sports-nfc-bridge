using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Fleck;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PCSC;
using PCSC.Monitoring;

namespace GamingCrmNfcService;

public sealed class NfcBridgeWorker : BackgroundService
{
    private readonly ILogger<NfcBridgeWorker> _logger;
    private readonly ServiceOptions _serviceOptions;
    private readonly WebSocketOptions _webSocketOptions;

    private readonly ConcurrentBag<IWebSocketConnection> _clients = new();
    private readonly ConcurrentDictionary<string, DateTime> _scanDebounceCache = new();
    private readonly ConcurrentDictionary<string, string> _readerLastUid = new();
    private readonly TimeSpan _debounceDuration = TimeSpan.FromSeconds(3);

    private string? _lastDiagUid;
    private string? _lastDiagPrinted;
    private int _diagScanCount;

    private readonly IContextFactory _contextFactory = ContextFactory.Instance;
    private SCardMonitor? _monitor;
    private List<string> _activeReaders = new();
    private readonly object _monitorLock = new();

    private WebSocketServer? _server;

    public NfcBridgeWorker(
        ILogger<NfcBridgeWorker> logger,
        IOptions<ServiceOptions> serviceOptions,
        IOptions<WebSocketOptions> webSocketOptions)
    {
        _logger = logger;
        _serviceOptions = serviceOptions.Value;
        _webSocketOptions = webSocketOptions.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Gaming CRM NFC Service starting. ServerUrl={ServerUrl}, DeviceId={DeviceId}, LocationId={LocationId}",
            string.IsNullOrWhiteSpace(_serviceOptions.ServerUrl) ? "(not configured)" : _serviceOptions.ServerUrl,
            string.IsNullOrWhiteSpace(_serviceOptions.DeviceId) ? "(not configured)" : _serviceOptions.DeviceId,
            string.IsNullOrWhiteSpace(_serviceOptions.LocationId) ? "(not configured)" : _serviceOptions.LocationId);

        FleckLog.Level = Fleck.LogLevel.Error;
        var bindUrl = $"ws://{_webSocketOptions.BindAddress}:{_webSocketOptions.Port}";
        _server = new WebSocketServer(bindUrl);

        try
        {
            _server.Start(socket =>
            {
                socket.OnOpen = () =>
                {
                    _clients.Add(socket);
                    _logger.LogInformation("[Socket] Client browser connected: {ClientId}", socket.ConnectionInfo.Id);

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
                    var updatedList = _clients.Where(c => c != socket).ToList();
                    _clients.Clear();
                    foreach (var c in updatedList)
                    {
                        _clients.Add(c);
                    }

                    _logger.LogInformation("[Socket] Client browser disconnected: {ClientId}", socket.ConnectionInfo.Id);
                };

                socket.OnError = ex =>
                {
                    _logger.LogError(ex, "[Socket] Error on client {ClientId}", socket.ConnectionInfo.Id);
                };
            });

            _logger.LogInformation("[Server] WebSocket server running on ws://localhost:{Port}", _webSocketOptions.Port);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "[Server] Failed to start WebSocket server on port {Port}", _webSocketOptions.Port);
            throw;
        }

        _logger.LogInformation("[System] Listening for USB NFC smartcard readers via Windows PC/SC");

        var monitorTask = ReaderPollingLoop(stoppingToken);

        try
        {
            await monitorTask;
        }
        finally
        {
            lock (_monitorLock)
            {
                if (_monitor != null)
                {
                    _monitor.CardInserted -= OnCardInserted;
                    _monitor.CardRemoved -= OnCardRemoved;
                    _monitor.Dispose();
                    _monitor = null;
                }
            }
        }
    }

    private async Task ReaderPollingLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var context = _contextFactory.Establish(SCardScope.System);
                var readersFound = context.GetReaders().ToList();

                var listChanged = false;
                lock (_monitorLock)
                {
                    if (readersFound.Count != _activeReaders.Count || !readersFound.All(_activeReaders.Contains))
                    {
                        listChanged = true;
                        _activeReaders = readersFound;
                    }
                }

                if (listChanged)
                {
                    _logger.LogWarning("[Hardware] NFC reader list changed. Found: {Readers}", string.Join(", ", readersFound));
                    SetupReaderMonitor(readersFound);

                    Broadcast(new
                    {
                        @event = "readers_list",
                        readers = GetConnectedReadersList()
                    });
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogError(ex, "[Hardware] Error polling card readers");
            }

            await Task.Delay(2000, token);
        }
    }

    private void SetupReaderMonitor(List<string> readers)
    {
        lock (_monitorLock)
        {
            if (_monitor != null)
            {
                _monitor.CardInserted -= OnCardInserted;
                _monitor.CardRemoved -= OnCardRemoved;
                _monitor.Dispose();
                _monitor = null;
            }

            if (readers.Count == 0)
            {
                _logger.LogWarning("[Hardware] No smart card readers connected");
                return;
            }

            _monitor = new SCardMonitor(_contextFactory, SCardScope.System);
            _monitor.CardInserted += OnCardInserted;
            _monitor.CardRemoved += OnCardRemoved;
            _monitor.Start(readers.ToArray());

            _logger.LogInformation("[Hardware] Monitoring NFC card reader: {Readers}", string.Join(", ", readers));
        }
    }

    private void OnCardInserted(object sender, CardStatusEventArgs e)
    {
        Task.Run(() => HandleCardInserted(e.ReaderName));
    }

    private void HandleCardInserted(string readerName)
    {
        _logger.LogInformation("[NFC] Band placed on reader: {ReaderName}", readerName);

        try
        {
            using var context = _contextFactory.Establish(SCardScope.System);
            using var reader = new SCardReader(context);

            var sc = reader.Connect(readerName, SCardShareMode.Shared, SCardProtocol.Any);
            if (sc != SCardError.Success)
            {
                _logger.LogError("[NFC] Failed to connect to card in reader {ReaderName}: {Error}", readerName, sc);
                return;
            }

            var apdu = new byte[] { 0xFF, 0xCA, 0x00, 0x00, 0x00 };
            _logger.LogDebug("[NFC] Transmitting APDU Command: {Apdu}", BitConverter.ToString(apdu));

            var receiveBuffer = new byte[256];
            var receivePci = new SCardPCI();
            var receiveBufferLength = receiveBuffer.Length;

            var scardError = reader.Transmit(
                SCardPCI.GetPci(reader.ActiveProtocol),
                apdu,
                apdu.Length,
                receivePci,
                receiveBuffer,
                ref receiveBufferLength);

            if (scardError != SCardError.Success)
            {
                _logger.LogError("[NFC] APDU transmit failed: {Error}", scardError);
                return;
            }

            var rawResponse = new byte[receiveBufferLength];
            Array.Copy(receiveBuffer, rawResponse, receiveBufferLength);
            var rawHex = BitConverter.ToString(rawResponse);
            _logger.LogDebug("[NFC] Received raw bytes (Length={Length}): {Raw}", receiveBufferLength, rawHex);

            if (receiveBufferLength < 2)
            {
                return;
            }

            var sw1 = receiveBuffer[receiveBufferLength - 2];
            var sw2 = receiveBuffer[receiveBufferLength - 1];
            _logger.LogDebug(
                "[NFC] Card status bytes (SW1 SW2): {Sw1:X2} {Sw2:X2} ({Status})",
                sw1,
                sw2,
                sw1 == 0x90 && sw2 == 0x00 ? "Success" : "Warning/Error");

            var uidBytes = new byte[receiveBufferLength - 2];
            Array.Copy(receiveBuffer, uidBytes, uidBytes.Length);
            var uid = BitConverter.ToString(uidBytes).Replace("-", "").ToUpperInvariant();

            if (uid.Length < 4)
            {
                return;
            }

            _readerLastUid[readerName] = uid;
            LogBandDiagDetail(uid, null, rawHex, "uid_read");

            var livePrinted = NfcTagReader.TryReadPrintedNumber(reader, receivePci, uid, fastOnly: true);
            var cachedPrinted = string.IsNullOrEmpty(livePrinted)
                ? NfcTagReader.GetCachedPrintedNumber(uid)
                : null;

            if (!string.IsNullOrEmpty(cachedPrinted))
            {
                _logger.LogInformation("[NDEF] Cached printed number for UID {Uid}: {Printed} (deferred to card_updated)", uid, cachedPrinted);
            }

            var printedNumber = livePrinted;
            if (!string.IsNullOrEmpty(livePrinted))
            {
                LogBandDiagDetail(uid, livePrinted, rawHex, "after_fast_ndef");
            }

            var now = DateTime.UtcNow;
            var shouldBroadcastInsert = true;
            if (_scanDebounceCache.TryGetValue(uid, out var lastInsertTime))
            {
                if (now - lastInsertTime < _debounceDuration)
                {
                    shouldBroadcastInsert = false;
                    _logger.LogWarning("[NFC] Skipping duplicate card_inserted for UID: {Uid}", uid);
                }
            }

            var displayForInsert = !string.IsNullOrEmpty(livePrinted) ? livePrinted : uid;

            if (shouldBroadcastInsert)
            {
                _scanDebounceCache[uid] = now;
                _logger.LogInformation("[NFC] SUCCESS! Wristband tag scanned UID: {Uid}", uid);
                if (!string.IsNullOrEmpty(livePrinted))
                {
                    _logger.LogInformation("[NDEF] Printed band number (live): {Printed}", livePrinted);
                }

                var insertPayload = new
                {
                    @event = "card_inserted",
                    card = new
                    {
                        uid,
                        displayNumber = displayForInsert,
                        printedNumber = livePrinted,
                        rawResponse = rawHex.Replace("-", "").ToUpperInvariant(),
                        sw1 = sw1.ToString("X2"),
                        sw2 = sw2.ToString("X2"),
                        blocks = new Dictionary<string, string>(),
                        reader = readerName,
                        type = "NFC Smartcard Tag"
                    }
                };

                _logger.LogInformation(
                    string.IsNullOrEmpty(livePrinted)
                        ? "[NFC] Broadcasting card_inserted (UID only): {Uid}"
                        : "[NFC] Broadcasting card_inserted (UID + live printed): {Printed}",
                    string.IsNullOrEmpty(livePrinted) ? uid : livePrinted);

                LogBandDiagComplete(uid, livePrinted, rawHex);
                Broadcast(insertPayload);
            }

            if (string.IsNullOrEmpty(printedNumber))
            {
                printedNumber = NfcTagReader.TryReadPrintedNumber(reader, receivePci, uid, fastOnly: false);
                if (!string.IsNullOrEmpty(printedNumber))
                {
                    _logger.LogInformation("[NDEF] Printed band number (full read): {Printed}", printedNumber);
                    BroadcastCardUpdated(uid, printedNumber, rawHex, sw1, sw2, readerName, new Dictionary<string, string>());
                }
                else if (!string.IsNullOrEmpty(cachedPrinted))
                {
                    _logger.LogInformation("[NDEF] Broadcasting cached printed number: {Printed}", cachedPrinted);
                    BroadcastCardUpdated(uid, cachedPrinted, rawHex, sw1, sw2, readerName, new Dictionary<string, string>());
                    printedNumber = cachedPrinted;
                }
                else
                {
                    _logger.LogWarning("[NDEF] No printed number found in tag memory");
                }
            }

            var cardBlocks = new Dictionary<string, string>();
            if (string.IsNullOrEmpty(printedNumber))
            {
                _logger.LogDebug("[NFC] Attempting to dump card memory blocks");

                for (byte blockNum = 0; blockNum < 40; blockNum++)
                {
                    var readApdu = new byte[] { 0xFF, 0xB0, 0x00, blockNum, 0x10 };
                    var blockBuffer = new byte[256];
                    var blockBufferLength = blockBuffer.Length;

                    var readError = reader.Transmit(
                        SCardPCI.GetPci(reader.ActiveProtocol),
                        readApdu,
                        readApdu.Length,
                        receivePci,
                        blockBuffer,
                        ref blockBufferLength);

                    if (readError != SCardError.Success || blockBufferLength < 2 || blockBuffer[blockBufferLength - 2] != 0x90)
                    {
                        readApdu = new byte[] { 0xFF, 0xB0, 0x00, blockNum, 0x04 };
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
                        var sw1B = blockBuffer[blockBufferLength - 2];
                        var sw2B = blockBuffer[blockBufferLength - 1];

                        if (sw1B == 0x90 && sw2B == 0x00)
                        {
                            var dataLen = blockBufferLength - 2;
                            var dataBytes = new byte[dataLen];
                            Array.Copy(blockBuffer, dataBytes, dataLen);

                            var hexData = BitConverter.ToString(dataBytes).Replace("-", "").ToUpperInvariant();
                            var asciiChars = new char[dataLen];
                            for (var idx = 0; idx < dataLen; idx++)
                            {
                                var b = dataBytes[idx];
                                asciiChars[idx] = b is >= 32 and <= 126 ? (char)b : '.';
                            }

                            cardBlocks[$"Block_{blockNum:D2}"] = hexData;
                            _logger.LogDebug(
                                "[NFC] Block {Block} (Hex): {Hex} | ASCII: {Ascii}",
                                blockNum,
                                hexData,
                                new string(asciiChars));
                        }
                    }
                }

                printedNumber = NfcTagReader.TryReadPrintedNumber(reader, receivePci, uid, fastOnly: false);
                if (!string.IsNullOrEmpty(printedNumber))
                {
                    _logger.LogInformation("[NDEF] Printed band number (retry after dump): {Printed}", printedNumber);
                    BroadcastCardUpdated(uid, printedNumber, rawHex, sw1, sw2, readerName, cardBlocks);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[NFC] Error handling card insertion");
        }
    }

    private void OnCardRemoved(object sender, CardStatusEventArgs e)
    {
        var readerName = e.ReaderName;
        _logger.LogInformation("[NFC] Band removed from reader: {ReaderName}", readerName);

        _readerLastUid.TryRemove(readerName, out var lastUid);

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

    private List<object> GetConnectedReadersList()
    {
        lock (_monitorLock)
        {
            return _activeReaders.Select(name => new
            {
                name,
                type = "USB CCID Smartcard Reader",
                connected = true,
                connectedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz")
            }).Cast<object>().ToList();
        }
    }

    private void Broadcast(object data)
    {
        var json = JsonSerializer.Serialize(data);
        if (json.Contains("\"card_", StringComparison.Ordinal))
        {
            _logger.LogDebug("[Bridge Tx RAW] ({Length} chars) {Payload}", json.Length, json);
        }

        foreach (var client in _clients)
        {
            if (client.IsAvailable)
            {
                client.Send(json);
            }
        }
    }

    private void BroadcastCardUpdated(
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
                uid,
                displayNumber = printedNumber,
                printedNumber,
                rawResponse = rawHex.Replace("-", "").ToUpperInvariant(),
                sw1 = sw1.ToString("X2"),
                sw2 = sw2.ToString("X2"),
                blocks,
                reader = readerName,
                type = "NFC Smartcard Tag"
            }
        });

        LogBandDiagComplete(uid, printedNumber, rawHex);
        _logger.LogInformation("[NFC] Broadcasting card_updated UID={Uid} printed={Printed}", uid, printedNumber);
    }

    private void LogBandDiagDetail(string uid, string? livePrinted, string rawApdu, string phase)
    {
        _logger.LogDebug(
            "[BandDiag] phase={Phase} | UID={Uid} | printed={Printed} | raw={Raw}",
            phase,
            uid,
            livePrinted ?? "(none)",
            rawApdu);
    }

    private void LogBandDiagComplete(string uid, string? livePrinted, string rawApdu)
    {
        _diagScanCount++;
        var sameUidAsPrevious = !string.IsNullOrEmpty(_lastDiagUid)
            && string.Equals(_lastDiagUid, uid, StringComparison.OrdinalIgnoreCase);
        var samePrintedAsPrevious = !string.IsNullOrEmpty(_lastDiagPrinted)
            && !string.IsNullOrEmpty(livePrinted)
            && string.Equals(_lastDiagPrinted, livePrinted, StringComparison.Ordinal);

        _logger.LogInformation(
            "[BandDiag #{Count}] COMPLETE | UID={Uid} | printed={Printed} | rawApdu={Raw}",
            _diagScanCount,
            uid,
            livePrinted ?? "(none)",
            rawApdu.Replace("-", "").ToUpperInvariant());

        if (sameUidAsPrevious && !string.IsNullOrEmpty(livePrinted)
            && !string.Equals(_lastDiagPrinted, livePrinted, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "[BandDiag] SAME hardware UID ({Uid}) but printed changed: {Previous} -> {Current}",
                uid,
                _lastDiagPrinted,
                livePrinted);
        }
        else if (sameUidAsPrevious)
        {
            _logger.LogWarning(
                "[BandDiag] SAME tag as previous scan (UID {Uid}, printed {Printed})",
                uid,
                livePrinted ?? _lastDiagPrinted);
        }
        else if (_lastDiagUid != null)
        {
            _logger.LogInformation(
                "[BandDiag] Different band — UID {PreviousUid} ({PreviousPrinted}) -> {Uid} ({Printed})",
                _lastDiagUid,
                _lastDiagPrinted ?? "?",
                uid,
                livePrinted ?? "?");
        }
        else
        {
            _logger.LogInformation("[BandDiag] First tag in session: UID={Uid} printed={Printed}", uid, livePrinted ?? "(none)");
        }

        if (!string.IsNullOrEmpty(livePrinted) && samePrintedAsPrevious && !sameUidAsPrevious)
        {
            _logger.LogWarning(
                "[BandDiag] SAME printed ({Printed}) on DIFFERENT UID — each band should have unique UID+printed pair",
                livePrinted);
        }

        _lastDiagUid = uid;
        if (!string.IsNullOrEmpty(livePrinted))
        {
            _lastDiagPrinted = livePrinted;
        }
    }
}
