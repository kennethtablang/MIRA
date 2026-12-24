using System.Net;
using System.Net.Http.Json;
using Mira.Application.Common;
using Mira.Application.Devices;
using Mira.Application.Library;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Domain.Enums;
using Mira.Server.Endpoints;
using Mira.Server.Hosting;
using Mira.Tests.Support;
using static Mira.Tests.Support.MiraTestHost;

namespace Mira.Tests.Integration;

public sealed class ServerTests : IAsyncLifetime
{
    private MiraTestHost _host = null!;

    public async Task InitializeAsync() => _host = await MiraTestHost.StartAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Health_is_anonymous_on_both_hosts_and_reveals_nothing_sensitive()
    {
        var device = _host.CreateAnonymousDeviceClient();
        var health = await ReadAsync<HealthDto>(await device.GetAsync("/api/v1/health"));
        Assert.Equal("ok", health.Status);

        using var anonymousAdmin = new HttpClient { BaseAddress = _host.Host.AdminBaseUri };
        var adminHealth = await anonymousAdmin.GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.OK, adminHealth.StatusCode);
        Assert.DoesNotContain("storage", await adminHealth.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Admin_api_requires_the_admin_token()
    {
        using var anonymousAdmin = new HttpClient { BaseAddress = _host.Host.AdminBaseUri };
        var problem = await ReadProblemAsync(await anonymousAdmin.GetAsync("/api/v1/storage/volumes"), HttpStatusCode.Unauthorized);
        Assert.Equal(ErrorCodes.Unauthorized, problem.GetProperty("code").GetString());

        anonymousAdmin.DefaultRequestHeaders.Add("X-Mira-Admin-Token", "wrong");
        await ReadProblemAsync(await anonymousAdmin.GetAsync("/api/v1/storage/volumes"), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Admin_endpoints_are_not_exposed_on_the_device_host()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await device.GetAsync("/api/v1/storage/volumes")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await device.GetAsync("/api/v1/devices")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await device.PostAsync("/api/v1/devices/pairing", null)).StatusCode);
    }

    [Fact]
    public async Task Storage_volumes_are_listed_and_a_destination_can_be_selected()
    {
        var volumes = await ReadAsync<List<VolumeDto>>(await _host.Admin.GetAsync("/api/v1/storage/volumes"));
        var volume = Assert.Single(volumes);
        Assert.Equal("Backup Drive", volume.Label);
        Assert.True(volume.TotalBytes > 0);
        Assert.False(volume.IsSelected);

        await _host.ConfigureDestinationAsync(@"Backups\MIRA");

        var destination = await ReadAsync<DestinationDto>(await _host.Admin.GetAsync("/api/v1/storage/destination"));
        Assert.True(destination.IsConfigured);
        Assert.Equal(@"Backups\MIRA", destination.RelativeRoot);
        Assert.Equal(StorageAvailability.Available, destination.Status.Availability);
        Assert.True(File.Exists(Path.Combine(_host.Volume.RootPath, "Backups", "MIRA", ".mira-destination.json")));
    }

    [Fact]
    public async Task Destination_folder_rejects_path_traversal()
    {
        var response = await _host.Admin.PutAsJsonAsync("/api/v1/storage/destination", new SetDestinationRequest(VolumeId, @"..\..\Windows"), Json);
        await ReadProblemAsync(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Phase1_milestone_pair_upload_verify_store_list_and_download()
    {
        await _host.ConfigureDestinationAsync();
        var (device, paired) = await _host.PairDeviceAsync("Pixel 8");

        var status = await ReadAsync<DeviceServerStatusDto>(await device.GetAsync("/api/v1/server/status"));
        Assert.True(status.AcceptingUploads);
        Assert.Equal(paired.DeviceId, status.DeviceId);

        var content = RandomBytes(ChunkSize * 2 + 1234); // 3 chunks, the last one partial
        var taken = new DateTimeOffset(2026, 7, 4, 10, 30, 0, TimeSpan.Zero);
        var completed = await UploadAsync(device, "IMG_0001.jpg", content, taken);

        Assert.False(completed.Duplicate);
        Assert.Equal(Sha256(content), completed.Sha256);

        // Stored on the selected drive, organized by device/category/date, byte-identical.
        var expectedPath = Path.Combine(_host.Volume.RootPath, "MIRA", "Library", "Pixel 8", "Photos", "2026", "07", "IMG_0001.jpg");
        Assert.True(File.Exists(expectedPath), $"Expected file at {expectedPath}");
        Assert.Equal(content, await File.ReadAllBytesAsync(expectedPath));

        // Staging is cleaned up after finalization.
        Assert.Empty(Directory.GetFiles(Path.Combine(_host.Volume.RootPath, "MIRA", ".mira", "staging")));

        // Listed for the device and the owner.
        var deviceFiles = await ReadAsync<PagedResult<BackupItemDto>>(await device.GetAsync("/api/v1/files"));
        var item = Assert.Single(deviceFiles.Items);
        Assert.Equal("IMG_0001.jpg", item.Name);
        Assert.Equal(FileCategory.Photo, item.Category);
        Assert.Equal(taken.UtcDateTime, item.OriginalCreatedAt);

        var adminFiles = await ReadAsync<PagedResult<BackupItemDto>>(await _host.Admin.GetAsync("/api/v1/files?search=IMG_00"));
        Assert.Single(adminFiles.Items);

        // Download round-trips the exact bytes.
        var downloaded = await device.GetByteArrayAsync($"/api/v1/files/{completed.FileId}/download");
        Assert.Equal(content, downloaded);

        // History records the outcome.
        var history = await ReadAsync<PagedResult<HistoryItemDto>>(await _host.Admin.GetAsync("/api/v1/backup/history"));
        var entry = Assert.Single(history.Items);
        Assert.Equal(UploadOutcome.Completed, entry.Outcome);
        Assert.Equal("Pixel 8", entry.DeviceName);
        Assert.Empty((await ReadAsync<PagedResult<HistoryItemDto>>(await _host.Admin.GetAsync("/api/v1/backup/history?problems=true"))).Items);

        // Completing again is idempotent.
        var again = await ReadAsync<UploadCompletedDto>(await device.PostAsync($"/api/v1/uploads/{completed.UploadId}/complete", null));
        Assert.Equal(completed.FileId, again.FileId);
    }

    [Fact]
    public async Task Multi_megabyte_chunks_are_written_intact_and_acknowledged_compactly()
    {
        // Chunks larger than the server's 1 MiB write buffer exercise the coalescing write path.
        const int bigChunk = 2 * 1024 * 1024 + 4096;
        await using var host = await MiraTestHost.StartAsync(bigChunk);
        await host.ConfigureDestinationAsync();
        var (device, _) = await host.PairDeviceAsync("Pixel 9");
        var content = RandomBytes(bigChunk * 2 + 777);
        var session = await CreateUploadAsync(device, "clip.mp4", content);
        Assert.Equal(3, session.TotalChunks);

        var acks = new List<ChunkReceivedDto>();
        foreach (var i in Enumerable.Range(0, session.TotalChunks))
        {
            acks.Add(await ReadAsync<ChunkReceivedDto>(await SendChunkAsync(device, session, content, i)));
        }

        Assert.Equal([1, 2, 3], acks.Select(a => a.ReceivedChunks));
        Assert.All(acks, a => Assert.Equal(3, a.TotalChunks));
        Assert.Equal(content.Length, acks[^1].ReceivedBytes);
        Assert.Equal(Sha256(content.AsSpan(bigChunk * 2).ToArray()), acks[^1].Sha256);

        var done = await ReadAsync<UploadCompletedDto>(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null));
        Assert.Equal(Sha256(content), done.Sha256);
        var stored = Directory.GetFiles(Path.Combine(host.DestinationRoot, "Library"), "clip.mp4", SearchOption.AllDirectories);
        Assert.Equal(content, await File.ReadAllBytesAsync(Assert.Single(stored)));
    }

    [Fact]
    public async Task Zero_byte_files_can_be_backed_up()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var completed = await UploadAsync(device, "empty.txt", []);
        Assert.Equal(0, completed.SizeBytes);
    }

    [Fact]
    public async Task Incomplete_upload_cannot_complete_and_is_not_listed()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(ChunkSize * 3);
        var session = await CreateUploadAsync(device, "video.mp4", content);
        await SendChunksAsync(device, session, content, [0, 2]);

        var problem = await ReadProblemAsync(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null), HttpStatusCode.Conflict);
        Assert.Equal(ErrorCodes.UploadIncomplete, problem.GetProperty("code").GetString());
        Assert.Equal(1, problem.GetProperty("missingChunks")[0].GetInt32());

        var files = await ReadAsync<PagedResult<BackupItemDto>>(await device.GetAsync("/api/v1/files"));
        Assert.Empty(files.Items);

        // Resume: the status lists what arrived; send the rest and complete.
        var resumed = await ReadAsync<UploadSessionDto>(await device.GetAsync($"/api/v1/uploads/{session.UploadId}"));
        Assert.Equal([0, 2], resumed.ReceivedChunks);
        await SendChunksAsync(device, session, content, [1]);
        var done = await ReadAsync<UploadCompletedDto>(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null));
        Assert.Equal(Sha256(content), done.Sha256);
    }

    [Fact]
    public async Task Full_file_hash_mismatch_is_rejected_and_nothing_is_stored()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(ChunkSize + 10);
        var session = await CreateUploadAsync(device, "doc.pdf", content, sha256: new string('a', 64));
        await SendChunksAsync(device, session, content, [0, 1]);

        var problem = await ReadProblemAsync(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null),
            HttpStatusCode.UnprocessableEntity);
        Assert.Equal(ErrorCodes.FileHashMismatch, problem.GetProperty("code").GetString());
        var problems = await ReadAsync<PagedResult<HistoryItemDto>>(await _host.Admin.GetAsync("/api/v1/backup/history?problems=true"));
        Assert.Equal(UploadOutcome.Failed, Assert.Single(problems.Items).Outcome);

        var status = await ReadAsync<UploadSessionDto>(await device.GetAsync($"/api/v1/uploads/{session.UploadId}"));
        Assert.Equal(UploadStatus.Failed, status.Status);
        Assert.False(Directory.Exists(Path.Combine(_host.Volume.RootPath, "MIRA", "Library", "Test Phone")));
    }

    [Fact]
    public async Task Corrupted_chunk_is_rejected_and_can_be_resent()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(ChunkSize * 2);
        var session = await CreateUploadAsync(device, "a.bin", content);

        var bad = await SendChunkAsync(device, session, content, 0, chunkHash: new string('0', 64));
        var problem = await ReadProblemAsync(bad, HttpStatusCode.UnprocessableEntity);
        Assert.Equal(ErrorCodes.ChunkHashMismatch, problem.GetProperty("code").GetString());

        await SendChunksAsync(device, session, content, [0, 1, 1]); // includes a duplicate retry of chunk 1
        var done = await ReadAsync<UploadCompletedDto>(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null));
        Assert.Equal(content.Length, done.SizeBytes);
    }

    [Fact]
    public async Task Wrong_size_chunk_is_rejected()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(ChunkSize * 2);
        var session = await CreateUploadAsync(device, "a.bin", content);
        var body = new ByteArrayContent(RandomBytes(100));
        await ReadProblemAsync(await device.PutAsync($"/api/v1/uploads/{session.UploadId}/chunks/0", body), HttpStatusCode.BadRequest);
        await ReadProblemAsync(await device.PutAsync($"/api/v1/uploads/{session.UploadId}/chunks/7", new ByteArrayContent(content)),
            HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Duplicate_content_is_stored_once_but_recorded_per_device()
    {
        await _host.ConfigureDestinationAsync();
        var (phone, _) = await _host.PairDeviceAsync("Phone");
        var (tablet, _) = await _host.PairDeviceAsync("Tablet");
        var content = RandomBytes(5000);

        var first = await UploadAsync(phone, "same.jpg", content);
        var second = await UploadAsync(tablet, "copy-of-same.jpg", content);

        Assert.False(first.Duplicate);
        Assert.True(second.Duplicate);
        Assert.Equal(first.FileId, second.FileId);
        Assert.NotEqual(first.BackupId, second.BackupId);

        var library = Path.Combine(_host.Volume.RootPath, "MIRA", "Library");
        Assert.Single(Directory.GetFiles(library, "*", SearchOption.AllDirectories));

        var tabletFiles = await ReadAsync<PagedResult<BackupItemDto>>(await tablet.GetAsync("/api/v1/files"));
        Assert.Equal("copy-of-same.jpg", Assert.Single(tabletFiles.Items).Name);
    }

    [Fact]
    public async Task Same_filename_different_content_never_overwrites()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync("Phone");
        var a = RandomBytes(1000);
        var b = RandomBytes(1000);
        var when = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        await UploadAsync(device, "IMG_1.jpg", a, when);
        await UploadAsync(device, "IMG_1.jpg", b, when);

        var folder = Path.Combine(_host.Volume.RootPath, "MIRA", "Library", "Phone", "Photos", "2026", "01");
        Assert.Equal(a, await File.ReadAllBytesAsync(Path.Combine(folder, "IMG_1.jpg")));
        Assert.Equal(b, await File.ReadAllBytesAsync(Path.Combine(folder, "IMG_1 (2).jpg")));
    }

    [Fact]
    public async Task Client_filenames_cannot_escape_the_storage_root()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync("Phone");
        var content = RandomBytes(100);
        var completed = await UploadAsync(device, @"..\..\..\evil\..\boot.ini", content);

        var file = await ReadAsync<StoredFileDto>(await device.GetAsync($"/api/v1/files/{completed.FileId}"));
        Assert.Equal("boot.ini", file.Name);
        Assert.DoesNotContain("..", file.RelativePath);
        Assert.False(File.Exists(Path.Combine(_host.Root, "boot.ini")));
    }

    [Fact]
    public async Task Devices_only_see_their_own_backups()
    {
        await _host.ConfigureDestinationAsync();
        var (phone, _) = await _host.PairDeviceAsync("Phone");
        var (tablet, _) = await _host.PairDeviceAsync("Tablet");
        var completed = await UploadAsync(phone, "private.jpg", RandomBytes(100));

        var tabletFiles = await ReadAsync<PagedResult<BackupItemDto>>(await tablet.GetAsync("/api/v1/files"));
        Assert.Empty(tabletFiles.Items);
        Assert.Equal(HttpStatusCode.NotFound, (await tablet.GetAsync($"/api/v1/files/{completed.FileId}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tablet.GetAsync($"/api/v1/uploads/{completed.UploadId}")).StatusCode);
    }

    [Fact]
    public async Task Gallery_lists_only_photos_and_videos_by_date_taken()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var day = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        await UploadAsync(device, "newest.jpg", RandomBytes(100), day.AddDays(2));
        await UploadAsync(device, "oldest.jpg", RandomBytes(100), day);
        await UploadAsync(device, "middle.mp4", RandomBytes(100), day.AddDays(1));
        await UploadAsync(device, "report.pdf", RandomBytes(100), day.AddDays(3));

        var gallery = await ReadAsync<PagedResult<BackupItemDto>>(await device.GetAsync("/api/v1/files?media=true&sort=Taken"));
        Assert.Equal(["newest.jpg", "middle.mp4", "oldest.jpg"], gallery.Items.Select(i => i.Name));
        Assert.Equal(3, gallery.TotalCount);

        var all = await ReadAsync<PagedResult<BackupItemDto>>(await device.GetAsync("/api/v1/files"));
        Assert.Equal("report.pdf", all.Items[0].Name); // default order is unchanged: latest backup first
        Assert.Equal(4, all.TotalCount);
    }

    [Fact]
    public async Task Thumbnails_are_upright_cached_and_private()
    {
        await _host.ConfigureDestinationAsync();
        var (phone, _) = await _host.PairDeviceAsync("Phone");
        var (tablet, _) = await _host.PairDeviceAsync("Tablet");
        var photo = await UploadAsync(phone, "sideways.jpg", SidewaysJpeg(3000, 1500));
        var url = $"/api/v1/files/{photo.FileId}/thumbnail";

        foreach (var (query, longest) in new[] { ("", 512), ("?size=Preview", 2048) })
        {
            using var response = await phone.GetAsync(url + query);
            await EnsureSuccess(response);
            Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
            using var image = System.Drawing.Image.FromStream(await response.Content.ReadAsStreamAsync());
            Assert.Equal(longest, image.Height); // stored 3000x1500 with "rotate 90", so it must come back as portrait
            Assert.Equal(longest / 2, image.Width);
        }

        await ReadProblemAsync(await phone.GetAsync($"{url}?size=7"), HttpStatusCode.BadRequest); // not a size: nothing is cached for it
        var cache = Directory.GetFiles(Path.Combine(_host.DestinationRoot, ".mira", "thumbnails"), "*", SearchOption.AllDirectories);
        Assert.Equal(2, cache.Length);
        Assert.Equal(await File.ReadAllBytesAsync(cache.Single(f => f.EndsWith("-grid.jpg"))), await phone.GetByteArrayAsync(url));

        await ReadProblemAsync(await tablet.GetAsync(url), HttpStatusCode.NotFound);

        var broken = await UploadAsync(phone, "broken.jpg", RandomBytes(500));
        var problem = await ReadProblemAsync(await phone.GetAsync($"/api/v1/files/{broken.FileId}/thumbnail"), HttpStatusCode.NotFound);
        Assert.Equal("THUMBNAIL_UNAVAILABLE", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Thumbnails_never_follow_links_to_other_files()
    {
        await _host.ConfigureDestinationAsync();
        var (phone, _) = await _host.PairDeviceAsync();
        var secret = Path.Combine(_host.Root, "secret.jpg");
        await File.WriteAllBytesAsync(secret, SidewaysJpeg(800, 400));

        // A real shortcut to a picture outside the library, uploaded as if it were a backup.
        var shortcut = Path.Combine(_host.Root, "made.lnk");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        var link = shell.CreateShortcut(shortcut);
        link.TargetPath = secret;
        link.Save();

        var uploaded = await UploadAsync(phone, "holiday.lnk", await File.ReadAllBytesAsync(shortcut));
        var problem = await ReadProblemAsync(await phone.GetAsync($"/api/v1/files/{uploaded.FileId}/thumbnail"), HttpStatusCode.NotFound);
        Assert.Equal("THUMBNAIL_UNAVAILABLE", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Download_serves_byte_ranges_for_video_streaming()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(200_000);
        var video = await UploadAsync(device, "clip.mp4", content);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{video.FileId}/download");
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(150_000, 159_999);
        using var response = await device.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(content[150_000..160_000], await response.Content.ReadAsByteArrayAsync());
    }

    private static byte[] SidewaysJpeg(int width, int height)
    {
        using var bitmap = new System.Drawing.Bitmap(width, height);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            g.Clear(System.Drawing.Color.Teal);
        }

        var orientation = (System.Drawing.Imaging.PropertyItem)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(System.Drawing.Imaging.PropertyItem));
        (orientation.Id, orientation.Type, orientation.Len, orientation.Value) = (0x0112, 3, 2, [6, 0]);
        bitmap.SetPropertyItem(orientation);
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg);
        return stream.ToArray();
    }

    [Fact]
    public async Task Pairing_codes_are_single_use()
    {
        var created = await ReadAsync<PairingCreatedDto>(await _host.Admin.PostAsync("/api/v1/devices/pairing", null));
        Assert.Contains(created.Code, created.QrPayload);
        Assert.Contains(_host.Host.CertificateFingerprint, created.QrPayload);

        var client = _host.CreateAnonymousDeviceClient();
        var request = new CompletePairingRequest(created.Code.ToLowerInvariant(), "Phone", DevicePlatform.Android, null);
        await ReadAsync<PairingResultDto>(await client.PostAsJsonAsync("/api/v1/devices/pairing/complete", request, Json));

        var reuse = await client.PostAsJsonAsync("/api/v1/devices/pairing/complete", request with { DeviceName = "Attacker" }, Json);
        var problem = await ReadProblemAsync(reuse, HttpStatusCode.Unauthorized);
        Assert.Equal(ErrorCodes.PairingInvalid, problem.GetProperty("code").GetString());

        var status = await ReadAsync<PairingStatusDto>(await _host.Admin.GetAsync($"/api/v1/devices/pairing/{created.Id}"));
        Assert.Equal(PairingState.Completed, status.State);
        Assert.Equal("Phone", status.DeviceName);
    }

    [Fact]
    public async Task Revoked_device_cannot_use_protected_endpoints()
    {
        await _host.ConfigureDestinationAsync();
        var (device, paired) = await _host.PairDeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await device.GetAsync("/api/v1/server/status")).StatusCode);

        await MiraTestHost.EnsureSuccess(await _host.Admin.DeleteAsync($"/api/v1/devices/{paired.DeviceId}"));

        var problem = await ReadProblemAsync(await device.GetAsync("/api/v1/server/status"), HttpStatusCode.Unauthorized);
        Assert.Equal(ErrorCodes.DeviceUnauthorized, problem.GetProperty("code").GetString());
        await ReadProblemAsync(await device.PostAsJsonAsync("/api/v1/uploads", new CreateUploadRequest("a", 1, new string('a', 64)), Json),
            HttpStatusCode.Unauthorized);

        var devices = await ReadAsync<List<DeviceDto>>(await _host.Admin.GetAsync("/api/v1/devices"));
        Assert.Equal(DeviceStatus.Revoked, Assert.Single(devices).Status);
    }

    [Fact]
    public async Task Unpaired_requests_are_rejected()
    {
        var anonymous = _host.CreateAnonymousDeviceClient();
        await ReadProblemAsync(await anonymous.GetAsync("/api/v1/files"), HttpStatusCode.Unauthorized);
        var forged = _host.CreateDeviceClient("not-a-real-token");
        await ReadProblemAsync(await forged.GetAsync("/api/v1/files"), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Disconnected_drive_pauses_uploads_without_falling_back_and_recovers_on_reconnect()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(ChunkSize + 1);
        var session = await CreateUploadAsync(device, "during-unplug.jpg", content);
        await SendChunksAsync(device, session, content, [0]);

        _host.Volumes.Unplug(VolumeId);
        await _host.WaitForStorageAsync(StorageAvailability.VolumeMissing);

        var status = await ReadAsync<DeviceServerStatusDto>(await device.GetAsync("/api/v1/server/status"));
        Assert.False(status.AcceptingUploads);
        Assert.False(status.Storage.Available);

        var create = await ReadProblemAsync(await device.PostAsJsonAsync("/api/v1/uploads",
            new CreateUploadRequest("new.jpg", 10, new string('b', 64)), Json), HttpStatusCode.ServiceUnavailable);
        Assert.Equal(ErrorCodes.StorageUnavailable, create.GetProperty("code").GetString());

        var chunk = await ReadProblemAsync(await SendChunkAsync(device, session, content, 1), HttpStatusCode.ServiceUnavailable);
        Assert.Equal(ErrorCodes.StorageUnavailable, chunk.GetProperty("code").GetString());

        // Nothing was written anywhere else (e.g. the data directory / system drive).
        Assert.Empty(Directory.GetFiles(_host.DataDirectory, "*.part", SearchOption.AllDirectories));

        _host.Volumes.Replug(_host.Volume);
        await _host.WaitForStorageAsync(StorageAvailability.Available);

        await SendChunksAsync(device, session, content, [1]);
        var done = await ReadAsync<UploadCompletedDto>(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null));
        Assert.Equal(Sha256(content), done.Sha256);
    }

    [Fact]
    public async Task A_different_drive_with_the_same_letter_is_not_accepted_as_the_destination()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();

        // Same volume identity, but the MIRA folder's identity marker is gone (e.g. a different, reformatted disk).
        File.Delete(Path.Combine(_host.Volume.RootPath, "MIRA", ".mira-destination.json"));
        await _host.WaitForStorageAsync(StorageAvailability.IdentityMismatch);

        await ReadProblemAsync(await device.PostAsJsonAsync("/api/v1/uploads",
            new CreateUploadRequest("x.jpg", 10, new string('c', 64)), Json), HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Insufficient_space_is_rejected_before_upload()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        _host.Volumes.SetFreeBytes(VolumeId, 1000);

        var problem = await ReadProblemAsync(await device.PostAsJsonAsync("/api/v1/uploads",
            new CreateUploadRequest("big.mp4", 5000, new string('d', 64)), Json), HttpStatusCode.InsufficientStorage);
        Assert.Equal(ErrorCodes.StorageFull, problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Upload_requires_a_configured_destination()
    {
        var (device, _) = await _host.PairDeviceAsync();
        var problem = await ReadProblemAsync(await device.PostAsJsonAsync("/api/v1/uploads",
            new CreateUploadRequest("a.jpg", 10, new string('e', 64)), Json), HttpStatusCode.ServiceUnavailable);
        Assert.Equal(ErrorCodes.StorageNotConfigured, problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Creating_an_upload_with_the_same_client_reference_is_idempotent()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(10);
        var first = await CreateUploadAsync(device, "a.jpg", content, clientReference: "media:42");
        var second = await CreateUploadAsync(device, "a.jpg", content, clientReference: "media:42");
        Assert.Equal(first.UploadId, second.UploadId);
    }

    [Fact]
    public async Task Concurrent_upload_limit_is_enforced()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        for (var i = 0; i < 3; i++)
        {
            await CreateUploadAsync(device, $"{i}.jpg", RandomBytes(10));
        }

        var problem = await ReadProblemAsync(await device.PostAsJsonAsync("/api/v1/uploads",
            new CreateUploadRequest("4.jpg", 10, new string('f', 64)), Json), HttpStatusCode.TooManyRequests);
        Assert.Equal(ErrorCodes.TooManyActiveUploads, problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Cancelled_upload_is_cleaned_up()
    {
        await _host.ConfigureDestinationAsync();
        var (device, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(ChunkSize + 1);
        var session = await CreateUploadAsync(device, "a.jpg", content);
        await SendChunksAsync(device, session, content, [0]);

        Assert.Equal(HttpStatusCode.NoContent, (await device.DeleteAsync($"/api/v1/uploads/{session.UploadId}")).StatusCode);
        var status = await ReadAsync<UploadSessionDto>(await device.GetAsync($"/api/v1/uploads/{session.UploadId}"));
        Assert.Equal(UploadStatus.Cancelled, status.Status);
        Assert.Empty(Directory.GetFiles(Path.Combine(_host.Volume.RootPath, "MIRA", ".mira", "staging")));
    }

    [Fact]
    public async Task Device_api_can_be_stopped_and_restarted_while_admin_stays_up()
    {
        var client = _host.CreateAnonymousDeviceClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/health")).StatusCode);

        var stopped = await ReadAsync<AdminServerStatusDto>(await _host.Admin.PostAsync("/api/v1/server/device-api/stop", null));
        Assert.Equal(ServerState.Stopped, stopped.DeviceApi.State);
        await Assert.ThrowsAsync<HttpRequestException>(() => _host.CreateAnonymousDeviceClient().GetAsync("/api/v1/health"));

        var started = await ReadAsync<AdminServerStatusDto>(await _host.Admin.PostAsync("/api/v1/server/device-api/start", null));
        Assert.Equal(ServerState.Running, started.DeviceApi.State);
        Assert.Equal(HttpStatusCode.OK, (await _host.CreateAnonymousDeviceClient().GetAsync("/api/v1/health")).StatusCode);
    }

    [Fact]
    public async Task State_survives_an_application_restart()
    {
        await _host.ConfigureDestinationAsync();
        var (_, paired) = await _host.PairDeviceAsync();
        var token = paired.Token;
        var content = RandomBytes(ChunkSize + 5);
        var completed = await UploadAsync(_host.CreateDeviceClient(token), "keep.jpg", content);
        var fingerprint = _host.Host.CertificateFingerprint;

        await _host.RestartAsync();

        Assert.Equal(fingerprint, _host.Host.CertificateFingerprint); // pinned certificate is stable
        await _host.WaitForStorageAsync(StorageAvailability.Available);
        var device = _host.CreateDeviceClient(token);
        Assert.Equal(content, await device.GetByteArrayAsync($"/api/v1/files/{completed.FileId}/download"));
    }
}
