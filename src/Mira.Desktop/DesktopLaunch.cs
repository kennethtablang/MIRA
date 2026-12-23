using System.IO;
using System.Text.Json;
using Mira.Server;
using Mira.Server.Updates;

namespace Mira.Desktop;

/// <summary>A launch problem that should be shown to the owner and stop startup safely.</summary>
internal sealed class LaunchException(string message) : Exception(message);

/// <summary>
/// Resolves the portable layout (SRS §2.6): the executable folder, the optional mira.json, and the
/// data directory. Fails safely instead of creating a database in an unexpected place.
/// </summary>
internal sealed class DesktopLaunch
{
    private sealed record PortableConfig(string? DataDirectory, int? DeviceApiPort);

    private DesktopLaunch(string exeDirectory, string dataDirectory, int deviceApiPort, string? devUiUrl, bool isDevelopment)
    {
        ExeDirectory = exeDirectory;
        DataDirectory = dataDirectory;
        DeviceApiPort = deviceApiPort;
        DevUiUrl = devUiUrl;
        IsDevelopment = isDevelopment;
    }

    public string ExeDirectory { get; }
    public string DataDirectory { get; }
    public int DeviceApiPort { get; }
    public string? DevUiUrl { get; }
    public bool IsDevelopment { get; }
    public string UiRoot => Path.Combine(ExeDirectory, "wwwroot");
    public string ConfigPath => Path.Combine(ExeDirectory, "mira.json");

    public static DesktopLaunch Resolve()
    {
        var exeDirectory = AppContext.BaseDirectory;
        var config = LoadConfig(Path.Combine(exeDirectory, "mira.json"));

        string dataDirectory;
        if (!string.IsNullOrWhiteSpace(config.DataDirectory))
        {
            dataDirectory = Path.GetFullPath(Environment.ExpandEnvironmentVariables(config.DataDirectory), exeDirectory);
            if (!Directory.Exists(dataDirectory))
            {
                throw new LaunchException(
                    $"The data folder configured in mira.json does not exist:\n\n{dataDirectory}\n\n" +
                    "Connect the drive that holds it, or correct \"dataDirectory\" in mira.json.");
            }
        }
        else
        {
            dataDirectory = Path.Combine(exeDirectory, "Data");
            try
            {
                Directory.CreateDirectory(dataDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw NotWritable(dataDirectory);
            }
        }

        if (!IsWritable(dataDirectory))
        {
            throw NotWritable(dataDirectory);
        }

        var port = config.DeviceApiPort ?? MiraHostOptions.DefaultDeviceApiPort;
        if (port is < 1024 or > 65535)
        {
            throw new LaunchException($"\"deviceApiPort\" in mira.json must be between 1024 and 65535 (found {port}).");
        }

#if DEBUG
        const bool isDevelopment = true;
#else
        var isDevelopment = Environment.GetEnvironmentVariable("MIRA_DEV") == "1";
#endif
        var devUiUrl = Environment.GetEnvironmentVariable("MIRA_UI_DEV_URL");
        if (string.IsNullOrWhiteSpace(devUiUrl) || !isDevelopment)
        {
            devUiUrl = null;
        }

        return new DesktopLaunch(exeDirectory, dataDirectory, port, devUiUrl?.TrimEnd('/'), isDevelopment);
    }

    public MiraHostOptions ToHostOptions(IDesktopShell shell) => new()
    {
        DataDirectory = DataDirectory,
        DeviceApiPort = DeviceApiPort,
        AdminPort = 0,
        Shell = shell,
        UiRootPath = UiRoot,
        UiDevServerOrigin = DevUiUrl is null ? null : new Uri(DevUiUrl).GetLeftPart(UriPartial.Authority),
        EnableApiDocs = IsDevelopment,
        // A development build must not replace its own output folder. The feed override is for testing the updater;
        // packages from it still have to be signed with the release key.
        Updates = IsDevelopment ? null : new UpdateOptions
        {
            InstallDirectory = Path.TrimEndingDirectorySeparator(ExeDirectory),
            Releases = NullIfEmpty(Environment.GetEnvironmentVariable("MIRA_UPDATE_FEED")) ?? Mira.Updates.UpdateFeed.DefaultReleases,
        },
        // Development only: a fixed admin token lets scripts and Swagger call the admin API.
        AdminToken = IsDevelopment ? NullIfEmpty(Environment.GetEnvironmentVariable("MIRA_DEV_ADMIN_TOKEN")) : null,
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static PortableConfig LoadConfig(string path)
    {
        if (!File.Exists(path))
        {
            return new PortableConfig(null, null);
        }

        try
        {
            return JsonSerializer.Deserialize<PortableConfig>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) ?? new PortableConfig(null, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new LaunchException($"mira.json could not be read:\n\n{ex.Message}");
        }
    }

    private static bool IsWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static LaunchException NotWritable(string directory) => new(
        $"MIRA cannot write to its data folder:\n\n{directory}\n\n" +
        "Copy the MIRA folder to a location you can write to (for example your Documents folder or an external drive, " +
        "not Program Files), or set \"dataDirectory\" in mira.json.");
}
