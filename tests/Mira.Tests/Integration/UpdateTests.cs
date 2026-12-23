using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Mira.Server.Endpoints;
using Mira.Server.Updates;
using Mira.Tests.Support;
using Mira.Updates;

namespace Mira.Tests.Integration;

public sealed class UpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mira-tests", Guid.NewGuid().ToString("N"));
    private readonly RSA _key = RSA.Create(2048);

    private string Install => Path.Combine(_root, "MIRA");
    private string Data => Path.Combine(Install, "Data");

    public UpdateTests()
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "mira.db"), "owner data");
        File.WriteAllText(Path.Combine(Install, "mira.json"), "owner config");
        File.WriteAllText(Path.Combine(Install, "MIRA.exe"), "old exe");
        File.WriteAllText(Path.Combine(Install, "app.dll"), "old dll");
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    private byte[] Signed(string version, byte[] package, RSA? key = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version,
            notes = "What's new",
            windows = new { file = "mira.zip", size = package.Length, sha256 = Convert.ToHexString(SHA256.HashData(package)) },
        });
        var signature = (key ?? _key).SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return JsonSerializer.SerializeToUtf8Bytes(new { payload = Convert.ToBase64String(payload), signature = Convert.ToBase64String(signature) });
    }

    /// <summary>A stand-in for the GitHub releases page.</summary>
    private static async Task<WebApplication> ServeAsync(byte[]? manifest, byte[] package)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/latest/download/MIRA-update.json", () => manifest is null ? Results.NotFound() : Results.Bytes(manifest));
        app.MapGet("/download/v9.0.0/mira.zip", () => Results.Bytes(package));
        await app.StartAsync();
        return app;
    }

    private UpdateService Service(WebApplication feed) => new(new UpdateOptions
    {
        InstallDirectory = Install,
        Releases = feed.Urls.First() + "/",
        PublicKeyPem = _key.ExportSubjectPublicKeyInfoPem(),
        CurrentVersion = "1.2.0",
    }, Data, NullLogger.Instance);

    private static async Task<UpdateStatusDto> SettledAsync(UpdateService service)
    {
        for (var i = 0; i < 100 && service.Status.State is UpdateState.Downloading; i++)
        {
            await Task.Delay(50);
        }

        return service.Status;
    }

    [Fact]
    public async Task An_update_is_found_downloaded_verified_and_staged()
    {
        var package = Zip(("MIRA.exe", "new exe"), ("wwwroot/index.html", "new ui"));
        await using var feed = await ServeAsync(Signed("9.0.0", package), package);
        await using var service = Service(feed);
        var staged = new TaskCompletionSource<string>();
        service.ReadyToInstall += staged.SetResult;

        await service.CheckAsync(manual: true, default);
        Assert.Equal(UpdateState.Available, service.Status.State);
        Assert.Equal("9.0.0", service.Status.AvailableVersion);
        Assert.Equal(package.Length, service.Status.SizeBytes);

        service.BeginInstall();
        var directory = await staged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("new exe", File.ReadAllText(Path.Combine(directory, "MIRA.exe")));
        Assert.Equal("old exe", File.ReadAllText(Path.Combine(Install, "MIRA.exe"))); // nothing is replaced while MIRA runs
    }

    [Fact]
    public async Task A_package_that_does_not_match_the_signed_hash_is_refused()
    {
        var real = Zip(("MIRA.exe", "new exe"));
        var tampered = real.ToArray();
        tampered[^30] ^= 1;
        await using var feed = await ServeAsync(Signed("9.0.0", real), tampered);
        await using var service = Service(feed);
        service.ReadyToInstall += _ => Assert.Fail("A damaged package must not be installed.");

        await service.CheckAsync(manual: true, default);
        service.BeginInstall();
        var status = await SettledAsync(service);

        Assert.Equal(UpdateState.Available, status.State); // can be retried
        Assert.Contains("damaged", status.Error);
        Assert.False(Directory.Exists(UpdateInstaller.StagedDirectory(Install)));
    }

    [Fact]
    public async Task Unsigned_older_and_missing_updates_are_not_offered()
    {
        var package = Zip(("MIRA.exe", "new exe"));
        using var stranger = RSA.Create(2048);
        await using (var forged = await ServeAsync(Signed("9.0.0", package, stranger), package))
        await using (var service = Service(forged))
        {
            await service.CheckAsync(manual: true, default);
            Assert.Equal(UpdateState.Failed, service.Status.State);
            Assert.Contains("isn't signed", service.Status.Error);
            Assert.Throws<Mira.Application.Common.MiraException>(service.BeginInstall);
        }

        foreach (var manifest in new[] { Signed("1.2.0", package), Signed("1.1.9", package), null })
        {
            await using var feed = await ServeAsync(manifest, package);
            await using var service = Service(feed);
            await service.CheckAsync(manual: true, default);
            Assert.Equal(UpdateState.UpToDate, service.Status.State);
        }
    }

    [Fact]
    public async Task An_unreachable_feed_is_only_reported_when_the_owner_asked()
    {
        var feed = await ServeAsync(null, []);
        await using var service = Service(feed);
        await feed.DisposeAsync();

        await service.CheckAsync(manual: false, default);
        Assert.Equal(UpdateState.Idle, service.Status.State);
        Assert.Null(service.Status.Error);

        await service.CheckAsync(manual: true, default);
        Assert.Equal(UpdateState.Failed, service.Status.State);
        Assert.NotNull(service.Status.Error);
    }

    [Fact]
    public void Applying_replaces_the_application_and_keeps_the_owners_files()
    {
        var staged = Stage(("MIRA.exe", "new exe"), ("app.dll", "new dll"), ("wwwroot/index.html", "new ui"));
        UpdateInstaller.Apply(staged, Install, TimeSpan.FromSeconds(1));

        Assert.Equal("new exe", Read("MIRA.exe"));
        Assert.Equal("new dll", Read("app.dll"));
        Assert.Equal("new ui", Read(@"wwwroot\index.html"));
        Assert.Equal("owner data", Read(@"Data\mira.db"));
        Assert.Equal("owner config", Read("mira.json"));

        UpdateInstaller.WriteResult(Install, new UpdateResult(true, "done"));
        Assert.Equal("done", UpdateInstaller.ReadResult(Install)?.Message);
        Assert.True(UpdateInstaller.TryCleanUp(Install));
        Assert.False(Directory.Exists(UpdateInstaller.WorkDirectory(Install)));
        Assert.Equal("new exe", Read("MIRA.exe"));
    }

    [Fact]
    public void A_file_in_use_undoes_the_whole_update()
    {
        var staged = Stage(("MIRA.exe", "new exe"), ("added.dll", "new file"), ("zz.dll", "new dll"));
        File.WriteAllText(Path.Combine(Install, "zz.dll"), "old zz");
        using (new FileStream(Path.Combine(Install, "zz.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => UpdateInstaller.Apply(staged, Install, TimeSpan.FromMilliseconds(300)));
        }

        Assert.Equal("old exe", Read("MIRA.exe"));
        Assert.Equal("old zz", Read("zz.dll"));
        Assert.False(File.Exists(Path.Combine(Install, "added.dll")));
    }

    [Theory]
    [InlineData("Data/mira.db")]
    [InlineData("data\\mira.db")]
    [InlineData("mira.json")]
    [InlineData("../outside.txt")]
    [InlineData("C:/outside.txt")]
    public void A_package_may_not_reach_the_owners_files(string entry)
    {
        Assert.Throws<InvalidDataException>(() => Stage(("MIRA.exe", "new exe"), (entry, "bad")));
        Assert.Equal("owner data", Read(@"Data\mira.db"));
    }

    [Fact]
    public void The_built_in_release_key_is_usable()
    {
        using var key = RSA.Create();
        key.ImportFromPem(UpdateFeed.ReleaseKey);
        Assert.Equal(3072, key.KeySize);
    }

    [Fact]
    public async Task Updates_are_off_unless_configured()
    {
        await using var host = await MiraTestHost.StartAsync();
        var status = await MiraTestHost.ReadAsync<AdminServerStatusDto>(await host.Admin.GetAsync("/api/v1/server/status"));
        Assert.Equal(UpdateState.Disabled, status.Update.State);
        await MiraTestHost.ReadProblemAsync(await host.Admin.PostAsync("/api/v1/updates/install", null), HttpStatusCode.BadRequest);
    }

    private string Stage(params (string Name, string Text)[] files)
    {
        var package = Path.Combine(_root, "package.zip");
        File.WriteAllBytes(package, Zip(files));
        return UpdateInstaller.Stage(package, Install);
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(Install, relative));
}
