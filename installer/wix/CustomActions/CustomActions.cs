using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using WixToolset.Dtf.WindowsInstaller;

namespace GamingCrmNfcService.Installer.CustomActions;

public static class CustomActions
{
    private const string ServiceName = "GamingCRMNFCService";
    private const string LogsFolder = @"C:\ProgramData\GamingCRM\Logs";
    private const string ProgramDataRoot = @"C:\ProgramData\GamingCRM";

    [CustomAction]
    public static ActionResult ValidateConfig(Session session)
    {
        try
        {
            var serverUrl = session["SERVERURL"] ?? string.Empty;
            var deviceId = session["DEVICEID"] ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(serverUrl))
            {
                if (!Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    session.Log("Invalid SERVERURL: {0}", serverUrl);
                    RecordValidationError(session, "Please enter a valid Backend Server URL (http:// or https://).");
                    return ActionResult.Failure;
                }
            }

            if (string.IsNullOrWhiteSpace(deviceId))
            {
                RecordValidationError(session, "Device ID is required.");
                return ActionResult.Failure;
            }

            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("ValidateConfig failed: {0}", ex);
            RecordValidationError(session, ex.Message);
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static ActionResult WriteAppSettings(Session session)
    {
        session.Log("Begin WriteAppSettings");
        try
        {
            var installFolder = (session["INSTALLFOLDER"] ?? string.Empty).TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(installFolder))
            {
                session.Log("INSTALLFOLDER is empty; skipping appsettings write.");
                return ActionResult.Success;
            }

            installFolder += "\\";
            var serverUrl = session["SERVERURL"] ?? string.Empty;
            var deviceId = session["DEVICEID"] ?? string.Empty;
            var locationId = session["LOCATIONID"] ?? string.Empty;
            var configPath = Path.Combine(installFolder, "appsettings.json");

            WriteAppSettingsFile(configPath, serverUrl, deviceId, locationId);
            session.Log("Wrote appsettings.json to {0}", configPath);
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("WriteAppSettings failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    [CustomAction]
    public static ActionResult GrantLogPermissions(Session session)
    {
        session.Log("Begin GrantLogPermissions");
        try
        {
            Directory.CreateDirectory(LogsFolder);
            Directory.CreateDirectory(ProgramDataRoot);

            RunProcess("icacls", $"\"{ProgramDataRoot}\" /grant \"NT AUTHORITY\\SYSTEM:(OI)(CI)F\" /T /C", ignoreExitCode: true);
            RunProcess("icacls", $"\"{ProgramDataRoot}\" /grant \"BUILTIN\\Administrators:(OI)(CI)F\" /T /C", ignoreExitCode: true);

            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("GrantLogPermissions failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    [CustomAction]
    public static ActionResult ConfigureServiceRecovery(Session session)
    {
        session.Log("Begin ConfigureServiceRecovery");
        try
        {
            RunProcess("sc.exe", $"failure {ServiceName} reset=86400 actions=restart/60000/restart/60000/restart/60000", ignoreExitCode: true);
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("ConfigureServiceRecovery failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    [CustomAction]
    public static ActionResult StartNfcService(Session session)
    {
        session.Log("Begin StartNfcService");
        try
        {
            for (var attempt = 1; attempt <= 8; attempt++)
            {
                RunProcess("sc.exe", $"start {ServiceName}", ignoreExitCode: true);
                System.Threading.Thread.Sleep(2000);

                var output = QueryServiceStatus();
                if (output.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    session.Log("Service is RUNNING (attempt {0}).", attempt);
                    return ActionResult.Success;
                }

                session.Log("Service not RUNNING yet (attempt {0}): {1}", attempt, output.Trim());
            }

            session.Log("Service did not reach RUNNING state after install; user can start manually.");
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("StartNfcService failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    [CustomAction]
    public static ActionResult VerifyServiceRunning(Session session)
    {
        session.Log("Begin VerifyServiceRunning");
        try
        {
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                var output = QueryServiceStatus();
                if (output.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    session.Log("Service is running (attempt {0}).", attempt);
                    return ActionResult.Success;
                }

                session.Log("Service not running yet (attempt {0}). Output: {1}", attempt, output);
                System.Threading.Thread.Sleep(2000);
            }

            session.Log("Service did not reach RUNNING state; install will continue. Check C:\\ProgramData\\GamingCRM\\Logs.");
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("VerifyServiceRunning failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    [CustomAction]
    public static ActionResult AddFirewallRules(Session session)
    {
        session.Log("Begin AddFirewallRules");
        try
        {
            var installFolder = (session["AddFirewallRules"] ?? string.Empty).TrimEnd('\\');
            var exePath = Path.Combine(installFolder, "GamingCrmNfcService.exe");

            RunProcess(
                "netsh",
                "advfirewall firewall add rule name=\"Gaming CRM NFC Service (WebSocket Inbound)\" dir=in action=allow protocol=TCP localport=9000 profile=any",
                ignoreExitCode: true);
            RunProcess(
                "netsh",
                $"advfirewall firewall add rule name=\"Gaming CRM NFC Service (Outbound)\" dir=out action=allow program=\"{exePath}\" enable=yes profile=any",
                ignoreExitCode: true);
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("AddFirewallRules failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    [CustomAction]
    public static ActionResult RemoveFirewallRules(Session session)
    {
        session.Log("Begin RemoveFirewallRules");
        try
        {
            RunProcess(
                "netsh",
                "advfirewall firewall delete rule name=\"Gaming CRM NFC Service (WebSocket Inbound)\"",
                ignoreExitCode: true);
            RunProcess(
                "netsh",
                "advfirewall firewall delete rule name=\"Gaming CRM NFC Service (Outbound)\"",
                ignoreExitCode: true);
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("RemoveFirewallRules failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    [CustomAction]
    public static ActionResult RemoveConfigAndLogs(Session session)
    {
        session.Log("Begin RemoveConfigAndLogs");
        try
        {
            var data = session["RemoveConfigAndLogs"] ?? string.Empty;
            var parts = data.Split('#');
            var installFolder = parts.Length > 0 ? parts[0].TrimEnd('\\') : string.Empty;
            var removeFlag = parts.Length > 1 ? parts[1] : string.Empty;

            if (removeFlag != "1")
            {
                session.Log("REMOVECONFIGANDLOGS not set; preserving configuration and logs.");
                return ActionResult.Success;
            }

            if (!string.IsNullOrWhiteSpace(installFolder))
            {
                var configPath = Path.Combine(installFolder, "appsettings.json");
                if (File.Exists(configPath))
                {
                    File.Delete(configPath);
                    session.Log("Deleted {0}", configPath);
                }
            }

            if (Directory.Exists(ProgramDataRoot))
            {
                Directory.Delete(ProgramDataRoot, recursive: true);
                session.Log("Deleted {0}", ProgramDataRoot);
            }

            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("RemoveConfigAndLogs failed: {0}", ex);
            return ActionResult.Success;
        }
    }

    private static void WriteAppSettingsFile(string configPath, string serverUrl, string deviceId, string locationId)
    {
        if (File.Exists(configPath))
        {
            var existing = File.ReadAllText(configPath);
            serverUrl = string.IsNullOrWhiteSpace(serverUrl) ? ReadJsonString(existing, "ServerUrl") : serverUrl.Trim();
            deviceId = string.IsNullOrWhiteSpace(deviceId) ? ReadJsonString(existing, "DeviceId") : deviceId.Trim();
            locationId = string.IsNullOrWhiteSpace(locationId) ? ReadJsonString(existing, "LocationId") : locationId.Trim();
        }
        else
        {
            serverUrl = serverUrl?.Trim() ?? string.Empty;
            deviceId = deviceId?.Trim() ?? string.Empty;
            locationId = locationId?.Trim() ?? string.Empty;
        }

        var json = new StringBuilder();
        json.AppendLine("{");
        json.AppendLine($"  \"ServerUrl\": \"{EscapeJson(serverUrl)}\",");
        json.AppendLine($"  \"DeviceId\": \"{EscapeJson(deviceId)}\",");
        json.AppendLine($"  \"LocationId\": \"{EscapeJson(locationId)}\",");
        json.AppendLine("  \"WebSocket\": { \"Port\": 9000, \"BindAddress\": \"0.0.0.0\" },");
        json.AppendLine("  \"Serilog\": {");
        json.AppendLine("    \"MinimumLevel\": { \"Default\": \"Information\" },");
        json.AppendLine("    \"WriteTo\": [");
        json.AppendLine("      {");
        json.AppendLine("        \"Name\": \"File\",");
        json.AppendLine("        \"Args\": {");
        json.AppendLine("          \"path\": \"C:\\\\ProgramData\\\\GamingCRM\\\\Logs\\\\nfc-service-.log\",");
        json.AppendLine("          \"rollingInterval\": \"Day\",");
        json.AppendLine("          \"retainedFileCountLimit\": 14,");
        json.AppendLine("          \"shared\": true");
        json.AppendLine("        }");
        json.AppendLine("      }");
        json.AppendLine("    ]");
        json.AppendLine("  }");
        json.AppendLine("}");

        File.WriteAllText(configPath, json.ToString(), Encoding.UTF8);
    }

    private static string ReadJsonString(string json, string key)
    {
        var pattern = $"\"{key}\"";
        var index = json.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return string.Empty;
        }

        var colon = json.IndexOf(':', index + pattern.Length);
        if (colon < 0)
        {
            return string.Empty;
        }

        var startQuote = json.IndexOf('"', colon + 1);
        if (startQuote < 0)
        {
            return string.Empty;
        }

        var endQuote = json.IndexOf('"', startQuote + 1);
        if (endQuote < 0)
        {
            return string.Empty;
        }

        return json.Substring(startQuote + 1, endQuote - startQuote - 1);
    }

    private static string EscapeJson(string value)
    {
        return (value ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private static string QueryServiceStatus()
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "sc.exe",
            Arguments = $"query {ServiceName}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });

        if (process == null)
        {
            return string.Empty;
        }

        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(15000);
        return output;
    }

    private static void RunProcess(string fileName, string arguments, bool ignoreExitCode = false)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });

        if (process == null)
        {
            throw new InvalidOperationException($"Unable to start {fileName}.");
        }

        process.WaitForExit(120000);
        if (!ignoreExitCode && process.ExitCode != 0)
        {
            var stderr = process.StandardError.ReadToEnd();
            var stdout = process.StandardOutput.ReadToEnd();
            throw new InvalidOperationException(
                $"{fileName} {arguments} failed with exit code {process.ExitCode}. {stdout} {stderr}");
        }
    }

    private static void RecordValidationError(Session session, string message)
    {
        using var record = new Record(3);
        record[1] = "Gaming CRM NFC Service Setup";
        record[2] = message;
        record[3] = "OK";
        session.Message(InstallMessage.Error, record);
    }
}
