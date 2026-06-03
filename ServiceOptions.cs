namespace GamingCrmNfcService;

public sealed class ServiceOptions
{
    public const string SectionName = "Service";

    public string ServerUrl { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string LocationId { get; set; } = string.Empty;
}

public sealed class WebSocketOptions
{
    public const string SectionName = "WebSocket";

    public int Port { get; set; } = 9000;
    public string BindAddress { get; set; } = "0.0.0.0";
}
