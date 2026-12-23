using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mira.Application.Common;
using Mira.Application.Library;
using Mira.Application.Storage;
using Mira.Server.Endpoints;
using Mira.Tests.Support;
using static Mira.Tests.Support.MiraTestHost;

namespace Mira.Tests.Integration;

/// <summary>The second copy on another drive: copying, repairing, deleting and taking over.</summary>
public sealed class MirrorTests : IAsyncLifetime
{
    private const string SecondId = @"\\?\Volume{99999999-2222-3333-4444-555555555555}\";

    private MiraTestHost _host = null!;
    private Mira.Application.Abstractions.VolumeInfo _second = null!;

    public async Task InitializeAsync()
    {
        _host = await MiraTestHost.StartAsync();
        await _host.ConfigureDestinationAsync();
        _second = _host.Volumes.Add(SecondId, Path.Combine(_host.Root, "SecondDrive"), "Second Drive");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private string SecondRoot => Path.Combine(_second.RootPath, "MIRA");
    private string[] Copies() => Files(SecondRoot);
    private string[] Originals() => Files(_host.DestinationRoot);

    private static string[] Files(string root)
    {
        var library = Path.Combine(root, "Library");
        return Directory.Exists(library) ? Directory.GetFiles(library, "*", SearchOption.AllDirectories).Order().ToArray() : [];
    }

    private Task<HttpResponseMessage> PutAsync(string volume = SecondId, string folder = "MIRA") =>
        _host.Admin.PutAsJsonAsync("/api/v1/mirror", new SetDestinationRequest(volume, folder), Json);

    private async Task<MirrorDto> SetUpAsync()
    {
        await EnsureSuccess(await PutAsync());
        await IdleAsync();
        return await RunAsync();
    }

    private async Task<MirrorDto> IdleAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            var state = await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"));
            if (state.Run is { Running: false, StartedAt: not null })
            {
                return state;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The second copy didn't finish.");
    }

    private async Task<MirrorDto> RunAsync(string action = "run")
    {
        var before = (await IdleAsync()).Run.FinishedAt;
        await EnsureSuccess(await _host.Admin.PostAsync("/api/v1/mirror/" + action, null));
        for (var i = 0; i < 100; i++)
        {
            var state = await IdleAsync();
            if (state.Run.FinishedAt != before)
            {
                return state;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The job didn't start.");
    }

    private async Task<IntegrityDto> CheckHealthAsync()
    {
        await EnsureSuccess(await _host.Admin.PostAsync("/api/v1/integrity/run", null));
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(50);
            var health = await ReadAsync<IntegrityDto>(await _host.Admin.GetAsync("/api/v1/integrity"));
            if (health.Run is { Running: false, FinishedAt: not null })
            {
                return health;
            }
        }

        throw new TimeoutException("The health check didn't finish.");
    }

    [Fact]
    public async Task New_files_are_copied_and_files_deleted_for_good_are_removed_even_if_the_drive_was_away()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var a = await UploadAsync(phone, "a.jpg", RandomBytes(300_000));
        var state = await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"));
        Assert.Equal((false, 1, 300_000), (state.IsConfigured, state.Pending, state.PendingBytes)); // to choose a large enough drive
        state = await SetUpAsync();
        Assert.Equal((1, 0), (state.Copied, state.Pending));
        Assert.NotNull(state.CompletedAt);
        Assert.Equal(File.ReadAllBytes(Assert.Single(Originals())), File.ReadAllBytes(Assert.Single(Copies())));

        await UploadAsync(phone, "b.jpg", RandomBytes(500));
        _host.Volumes.Unplug(SecondId);
        state = await RunAsync();
        Assert.False(state.IsAvailable);
        Assert.Equal(1, state.Pending);
        Assert.Contains("not connected", state.Run.Message);

        // Trash alone changes nothing on the second drive.
        await EnsureSuccess(await phone.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest([a.BackupId], FileAction.Trash), Json));
        await EnsureSuccess(await _host.Admin.PostAsJsonAsync("/api/v1/files/trash/empty", new BackupIdsRequest(null), Json));
        Assert.Single(Copies());

        _host.Volumes.Replug(_second);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Copies()[0])!, "mine.txt"), "not from MIRA");
        state = await RunAsync();
        Assert.Equal((1, 0), (state.Copied, state.Pending));
        Assert.Equal(["b.jpg", "mine.txt"], Copies().Select(f => Path.GetFileName(f)!));
    }

    [Fact]
    public async Task A_damaged_original_never_replaces_its_copy_and_is_repaired_from_it()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var good = RandomBytes(200_000);
        await UploadAsync(phone, "a.jpg", good);
        await UploadAsync(phone, "gone.jpg", RandomBytes(900));
        await SetUpAsync();
        var never = await UploadAsync(phone, "never-copied.jpg", RandomBytes(700));

        var original = Originals().Single(f => f.EndsWith("a.jpg"));
        var bad = (byte[])good.Clone();
        bad[1000] ^= 1;
        File.WriteAllBytes(original, bad);
        File.Delete(Originals().Single(f => f.EndsWith("gone.jpg")));
        File.WriteAllBytes(Originals().Single(f => f.EndsWith("never-copied.jpg")), RandomBytes(700));

        var state = await RunAsync(); // finds the damage in the new file while copying, and doesn't copy it
        Assert.Equal((2, 0), (state.Copied, state.Pending));
        Assert.Equal(good, File.ReadAllBytes(Copies().Single(f => f.EndsWith("a.jpg"))));
        Assert.DoesNotContain(Copies(), f => f.EndsWith("never-copied.jpg"));

        var health = await CheckHealthAsync();
        Assert.Equal((2, 1), (health.Damaged, health.Missing));
        Assert.Equal(2, health.Problems.Count(p => p.HasCopy));

        state = await RunAsync("repair");
        Assert.Contains("Repaired: 2. Could not be repaired, because there is no good copy: 1.", state.Run.Message);
        Assert.Equal(good, File.ReadAllBytes(original));
        Assert.Equal(bad, File.ReadAllBytes(Directory.GetFiles(Path.Combine(_host.DestinationRoot, ".mira", "damaged")).Single()));
        health = await CheckHealthAsync();
        Assert.Equal(never.FileId, Assert.Single(health.Problems).FileId);
    }

    [Fact]
    public async Task The_second_drive_takes_over_when_the_main_drive_is_lost()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(150_000);
        var a = await UploadAsync(phone, "a.jpg", content);
        await SetUpAsync();
        var late = await UploadAsync(phone, "late.jpg", RandomBytes(400)); // not copied before the drive failed
        await ReadProblemAsync(await _host.Admin.PostAsync("/api/v1/mirror/take-over", null), HttpStatusCode.BadRequest);

        _host.Volumes.Unplug(VolumeId);
        await _host.WaitForStorageAsync(StorageAvailability.VolumeMissing);
        Assert.True((await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"))).CanTakeOver);
        Assert.Equal(new TakeOverDto(1, 1), await ReadAsync<TakeOverDto>(await _host.Admin.PostAsync("/api/v1/mirror/take-over", null)));
        await _host.WaitForStorageAsync(StorageAvailability.Available);

        Assert.Equal(content, await phone.GetByteArrayAsync($"/api/v1/files/{a.FileId}/download"));
        await UploadAsync(phone, "new.jpg", RandomBytes(300));
        Assert.Equal(["a.jpg", "new.jpg"], Copies().Select(f => Path.GetFileName(f)!));
        Assert.False((await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"))).IsConfigured);

        // The old drive works again: nothing on it was lost, and it can't be overwritten as a second copy.
        _host.Volumes.Replug(_host.Volume);
        await EnsureSuccess(await phone.GetAsync($"/api/v1/files/{late.FileId}/download"));
        await ReadProblemAsync(await PutAsync(VolumeId), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_main_folder_can_be_chosen_again()
    {
        var before = await ReadAsync<DestinationDto>(await _host.Admin.GetAsync("/api/v1/storage/destination"));
        await _host.ConfigureDestinationAsync();
        Assert.Equal(before.Id, (await ReadAsync<DestinationDto>(await _host.Admin.GetAsync("/api/v1/storage/destination"))).Id);

        // A marker that can't be read is replaced.
        var marker = Path.Combine(_host.DestinationRoot, ".mira-destination.json");
        File.SetAttributes(marker, FileAttributes.Normal);
        File.WriteAllText(marker, "broken");
        File.SetAttributes(marker, FileAttributes.Hidden);
        await _host.ConfigureDestinationAsync();
        await _host.WaitForStorageAsync(StorageAvailability.Available);
    }

    [Fact]
    public async Task Unsuitable_drives_are_refused()
    {
        await ReadProblemAsync(await PutAsync(VolumeId, "Copy"), HttpStatusCode.BadRequest); // same drive
        Directory.CreateDirectory(Path.Combine(_second.RootPath, "Other", "Library"));
        await ReadProblemAsync(await PutAsync(SecondId, "Other"), HttpStatusCode.BadRequest); // someone else's library
        await SetUpAsync();
        await ReadProblemAsync(await _host.Admin.PutAsJsonAsync("/api/v1/storage/destination", new SetDestinationRequest(SecondId, "New"), Json), HttpStatusCode.BadRequest);
        Assert.Equal(HttpStatusCode.NotFound, (await _host.CreateAnonymousDeviceClient().GetAsync("/api/v1/mirror")).StatusCode);

        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(5000));
        _host.Volumes.SetFreeBytes(SecondId, 1000);
        var state = await RunAsync();
        Assert.Contains("full", state.Run.Message);
        Assert.Equal(1, state.Pending);
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task Stopping_and_choosing_the_same_folder_again_reuses_the_copies_and_repairs_bad_ones()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(5000));
        await SetUpAsync();
        var copy = Assert.Single(Copies());
        await EnsureSuccess(await _host.Admin.DeleteAsync("/api/v1/mirror"));
        Assert.Equal(copy, Assert.Single(Copies())); // stopping deletes nothing

        var state = await SetUpAsync();
        Assert.Equal(1, state.Copied);
        Assert.Equal(copy, Assert.Single(Copies()));

        // A month later the copies are read again.
        File.WriteAllBytes(copy, RandomBytes(5000));
        await using (var db = _host.OpenDatabase())
        {
            var old = DateTime.UtcNow.AddDays(-31);
            await db.StoredFiles.ExecuteUpdateAsync(s => s.SetProperty(f => f.MirroredAt, old));
        }

        await RunAsync();
        Assert.Equal(File.ReadAllBytes(Assert.Single(Originals())), File.ReadAllBytes(Assert.Single(Copies())));
    }

    [Fact]
    public async Task The_saved_database_can_replace_a_lost_one()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(5000));
        await EnsureSuccess(await phone.PostAsJsonAsync("/api/v1/albums", new AlbumNameRequest("Trip"), Json));
        await SetUpAsync();
        await RunAsync();
        await using (var scope = _host.Host.AdminServices.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MirrorService>().SaveDatabaseToMainDriveAsync(default);
        }

        Assert.Single(Directory.GetFiles(Path.Combine(_host.DestinationRoot, ".mira", "database")));
        var saved = Assert.Single(Directory.GetFiles(Path.Combine(SecondRoot, ".mira", "database")));

        await _host.StopAsync();
        foreach (var file in Directory.GetFiles(_host.DataDirectory, "mira.db*"))
        {
            File.Delete(file);
        }

        File.Copy(saved, Path.Combine(_host.DataDirectory, "mira.db"));
        await _host.StartAgainAsync();
        phone = _host.CreateDeviceClient(device.Token);
        Assert.Equal("a.jpg", Assert.Single((await ReadAsync<PagedResult<BackupItemDto>>(await phone.GetAsync("/api/v1/files"))).Items).Name);
        Assert.Equal("Trip", Assert.Single(await ReadAsync<List<AlbumDto>>(await phone.GetAsync("/api/v1/albums"))).Name);
    }
}
