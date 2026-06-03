using GamingCrmNfcService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;

EnsureProgramDataReady();

var host = Host.CreateDefaultBuilder(args)
    .UseContentRoot(AppDomain.CurrentDomain.BaseDirectory)
    .UseWindowsService(options => options.ServiceName = "GamingCRMNFCService")
    .UseSerilog((context, services, configuration) =>
    {
        configuration
            .ReadFrom.Configuration(context.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext();
    })
    .ConfigureServices((context, services) =>
    {
        services.Configure<ServiceOptions>(context.Configuration);
        services.Configure<WebSocketOptions>(context.Configuration.GetSection(WebSocketOptions.SectionName));
        services.AddWindowsService(options => options.ServiceName = "GamingCRMNFCService");
        services.AddHostedService<NfcBridgeWorker>();
    })
    .Build();

await host.RunAsync();

static void EnsureProgramDataReady()
{
    var logsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "GamingCRM",
        "Logs");

    try
    {
        Directory.CreateDirectory(logsPath);

        var testFile = Path.Combine(logsPath, ".write-test");
        File.WriteAllText(testFile, DateTime.UtcNow.ToString("O"));
        File.Delete(testFile);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[ERROR] Failed to initialize log directory at {logsPath}: {ex.Message}");
    }
}
