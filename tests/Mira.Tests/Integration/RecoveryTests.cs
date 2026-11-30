using Microsoft.EntityFrameworkCore;
using Mira.Application.Uploads;
using Mira.Domain.Enums;
using Mira.Tests.Support;
using static Mira.Tests.Support.MiraTestHost;

namespace Mira.Tests.Integration;

/// <summary>
/// NFR-REL-002 / SRS §11.1: a crash between moving the file and recording it must neither lose the
/// file nor report an incomplete upload as completed.
/// </summary>
public sealed class RecoveryTests : IAsyncLifetime
{
    private MiraTestHost _host = null!;

    public async Task InitializeAsync() => _host = await MiraTestHost.StartAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<(string Token, UploadSessionDto Session, byte[] Content)> PrepareFullyReceivedUploadAsync()
    {
        await _host.ConfigureDestinationAsync();
        var (device, paired) = await _host.PairDeviceAsync();
        var content = RandomBytes(ChunkSize + 77);
        var session = await CreateUploadAsync(device, "crash.jpg", content);
        await SendChunksAsync(device, session, content, Enumerable.Range(0, session.TotalChunks));
        return (paired.Token, session, content);
    }

    [Fact]
    public async Task Crash_after_move_before_metadata_is_completed_on_next_start()
    {
        var (token, session, content) = await PrepareFullyReceivedUploadAsync();
        await _host.StopAsync();

        // Fabricate the crash: status Finalizing recorded, file moved into the library, no metadata yet.
        const string relative = "Recovered/crash.jpg";
        await using (var db = _host.OpenDatabase())
        {
            var row = await db.UploadSessions.SingleAsync(s => s.Id == session.UploadId);
            row.Status = UploadStatus.Finalizing;
            row.FinalRelativePath = relative;
            await db.SaveChangesAsync();
        }

        var finalPath = Path.Combine(_host.DestinationRoot, "Library", "Recovered", "crash.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        File.Move(Path.Combine(_host.DestinationRoot, ".mira", "staging", $"{session.UploadId:N}.part"), finalPath);

        await _host.StartAgainAsync();

        var device = _host.CreateDeviceClient(token);
        var status = await ReadAsync<UploadSessionDto>(await device.GetAsync($"/api/v1/uploads/{session.UploadId}"));
        Assert.Equal(UploadStatus.Completed, status.Status);
        Assert.Equal(content, await device.GetByteArrayAsync($"/api/v1/files/{status.FileId}/download"));
    }

    [Fact]
    public async Task Crash_before_move_returns_upload_to_receiving_so_the_client_can_complete_again()
    {
        var (token, session, content) = await PrepareFullyReceivedUploadAsync();
        await _host.StopAsync();

        await using (var db = _host.OpenDatabase())
        {
            var row = await db.UploadSessions.SingleAsync(s => s.Id == session.UploadId);
            row.Status = UploadStatus.Finalizing;
            row.FinalRelativePath = "Never/moved.jpg";
            await db.SaveChangesAsync();
        }

        await _host.StartAgainAsync();

        var device = _host.CreateDeviceClient(token);
        var status = await ReadAsync<UploadSessionDto>(await device.GetAsync($"/api/v1/uploads/{session.UploadId}"));
        Assert.Equal(UploadStatus.Receiving, status.Status);
        Assert.Null(status.FileId);

        var done = await ReadAsync<UploadCompletedDto>(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null));
        Assert.Equal(content, await device.GetByteArrayAsync($"/api/v1/files/{done.FileId}/download"));
    }

    [Fact]
    public async Task Crash_with_data_lost_marks_upload_failed_not_completed()
    {
        var (token, session, _) = await PrepareFullyReceivedUploadAsync();
        await _host.StopAsync();

        await using (var db = _host.OpenDatabase())
        {
            var row = await db.UploadSessions.SingleAsync(s => s.Id == session.UploadId);
            row.Status = UploadStatus.Finalizing;
            row.FinalRelativePath = "Lost/file.jpg";
            await db.SaveChangesAsync();
        }

        File.Delete(Path.Combine(_host.DestinationRoot, ".mira", "staging", $"{session.UploadId:N}.part"));
        await _host.StartAgainAsync();

        var status = await ReadAsync<UploadSessionDto>(
            await _host.CreateDeviceClient(token).GetAsync($"/api/v1/uploads/{session.UploadId}"));
        Assert.Equal(UploadStatus.Failed, status.Status);
        Assert.Null(status.FileId);
    }
}
