using Android;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using AndroidX.Core.Content;
using Mira.Mobile.Core;
using AUri = Android.Net.Uri;

namespace Mira.Mobile.Platforms.Android;

/// <summary>Photo and video discovery through MediaStore (FR-BKP-002). Only the shared media library is read (FR-BKP-010).</summary>
public sealed class AndroidMediaSource : IMediaSource
{
    private static Context Context => global::Android.App.Application.Context;

    private static bool Granted(string permission) => ContextCompat.CheckSelfPermission(Context, permission) == Permission.Granted;

    public bool HasMediaAccess => OperatingSystem.IsAndroidVersionAtLeast(33)
        ? Granted(Manifest.Permission.ReadMediaImages) || Granted(Manifest.Permission.ReadMediaVideo) ||
          (OperatingSystem.IsAndroidVersionAtLeast(34) && Granted(Manifest.Permission.ReadMediaVisualUserSelected))
        : Granted(Manifest.Permission.ReadExternalStorage);

    public async Task<bool> RequestMediaAccessAsync()
    {
        await MainThread.InvokeOnMainThreadAsync(() => Permissions.RequestAsync<MediaPermission>());
        return HasMediaAccess;
    }

    public IReadOnlyList<QueueItem> Scan(bool photos, bool videos)
    {
        var items = new List<QueueItem>();
        if (photos)
        {
            Query(MediaStore.Images.Media.GetContentUri(MediaStore.VolumeExternal)!, MediaKind.Photo, items);
        }

        if (videos)
        {
            Query(MediaStore.Video.Media.GetContentUri(MediaStore.VolumeExternal)!, MediaKind.Video, items);
        }

        return items;
    }

    public Stream Open(QueueItem item)
    {
        if (!item.Uri.StartsWith("content://", StringComparison.Ordinal))
        {
            return new FileStream(item.Uri, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        }

        var uri = AUri.Parse(item.Uri)!;
        var resolver = Context.ContentResolver!;
        try
        {
            // Android redacts photo location metadata unless the original is requested explicitly.
            // Backups must be byte-for-byte originals (FR-BKP-008).
            if (item.Kind is MediaKind.Photo or MediaKind.Video && Granted(Manifest.Permission.AccessMediaLocation))
            {
                try
                {
                    return resolver.OpenInputStream(MediaStore.SetRequireOriginal(uri)!)!;
                }
                catch (Java.Lang.UnsupportedOperationException)
                {
                }
                catch (Java.Lang.SecurityException)
                {
                }
            }

            return resolver.OpenInputStream(uri) ?? throw new FileNotFoundException(item.Name);
        }
        catch (Java.IO.FileNotFoundException ex)
        {
            throw new FileNotFoundException(item.Name, ex);
        }
        catch (Java.Lang.SecurityException ex)
        {
            throw new UnauthorizedAccessException("MIRA no longer has permission to read this file.", ex);
        }
    }

    private static void Query(AUri collection, MediaKind kind, List<QueueItem> items)
    {
        string[] projection = ["_id", "_display_name", "_size", "mime_type", "datetaken", "date_added", "date_modified"];
        using var cursor = Context.ContentResolver!.Query(collection, projection, "is_pending = 0 AND _size > 0", null, "_id ASC");
        if (cursor is null)
        {
            return;
        }

        var id = cursor.GetColumnIndexOrThrow("_id");
        var name = cursor.GetColumnIndexOrThrow("_display_name");
        var size = cursor.GetColumnIndexOrThrow("_size");
        var mime = cursor.GetColumnIndexOrThrow("mime_type");
        var taken = cursor.GetColumnIndexOrThrow("datetaken");
        var added = cursor.GetColumnIndexOrThrow("date_added");
        var modified = cursor.GetColumnIndexOrThrow("date_modified");

        while (cursor.MoveToNext())
        {
            var rowId = cursor.GetLong(id);
            var modifiedSeconds = cursor.IsNull(modified) ? 0 : cursor.GetLong(modified);
            var bytes = cursor.GetLong(size);
            DateTimeOffset? created = !cursor.IsNull(taken) && cursor.GetLong(taken) > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(cursor.GetLong(taken))
                : !cursor.IsNull(added) ? DateTimeOffset.FromUnixTimeSeconds(cursor.GetLong(added)) : null;
            items.Add(new QueueItem
            {
                // An edited photo is a new version: it gets a new key and is backed up again.
                SourceKey = $"ms:{(kind == MediaKind.Photo ? "img" : "vid")}:{rowId}:{modifiedSeconds}:{bytes}",
                Uri = ContentUris.WithAppendedId(collection, rowId).ToString()!,
                Name = cursor.GetString(name) is { Length: > 0 } n ? n : $"{rowId}",
                MimeType = cursor.GetString(mime),
                SizeBytes = bytes,
                CreatedAt = created,
                ModifiedAt = modifiedSeconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(modifiedSeconds) : null,
                Kind = kind,
            });
        }
    }

    /// <summary>Photos + videos (Android 13+ split permissions) and unredacted location metadata.</summary>
    private sealed class MediaPermission : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            OperatingSystem.IsAndroidVersionAtLeast(33)
                ?
                [
                    (Manifest.Permission.ReadMediaImages, true),
                    (Manifest.Permission.ReadMediaVideo, true),
                    (Manifest.Permission.AccessMediaLocation, true),
                ]
                :
                [
                    (Manifest.Permission.ReadExternalStorage, true),
                    (Manifest.Permission.AccessMediaLocation, true),
                ];
    }
}

public sealed class AndroidDeviceConditions : IDeviceConditions
{
    private static global::Android.Net.ConnectivityManager? Connectivity =>
        global::Android.App.Application.Context.GetSystemService(Context.ConnectivityService) as global::Android.Net.ConnectivityManager;

    public bool IsOnline
    {
        get
        {
            var cm = Connectivity;
            var caps = cm?.GetNetworkCapabilities(cm.ActiveNetwork);
            // "Internet" rather than "validated": a home LAN without internet access is still a fine path to the PC.
            return caps is not null && caps.HasCapability(global::Android.Net.NetCapability.Internet);
        }
    }

    public bool IsOnUnmeteredNetwork => Connectivity is { } cm && cm.ActiveNetwork is not null && !cm.IsActiveNetworkMetered;

    public bool IsCharging => Battery.Default.State is BatteryState.Charging or BatteryState.Full || Battery.Default.PowerSource is not BatteryPowerSource.Battery;
}

/// <summary>Restores files into the shared collections so they show up in Gallery / Files.</summary>
public sealed class AndroidFileSaver : IFileSaver
{
    public (Stream Stream, Func<bool, Task> Finish) CreateDownload(string fileName, string mimeType)
    {
        var resolver = global::Android.App.Application.Context.ContentResolver!;
        var (collection, folder) = mimeType switch
        {
            _ when mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) =>
                (MediaStore.Images.Media.GetContentUri(MediaStore.VolumeExternalPrimary)!, global::Android.OS.Environment.DirectoryPictures),
            _ when mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) =>
                (MediaStore.Video.Media.GetContentUri(MediaStore.VolumeExternalPrimary)!, global::Android.OS.Environment.DirectoryMovies),
            _ => (MediaStore.Downloads.GetContentUri(MediaStore.VolumeExternalPrimary)!, global::Android.OS.Environment.DirectoryDownloads),
        };

        var values = new ContentValues();
        values.Put("_display_name", fileName);
        values.Put("mime_type", mimeType);
        values.Put("relative_path", $"{folder}/MIRA");
        values.Put("is_pending", 1);
        var uri = resolver.Insert(collection, values) ?? throw new IOException("Could not create the file on this phone.");
        var stream = resolver.OpenOutputStream(uri, "w") ?? throw new IOException("Could not open the file for writing.");

        return (stream, async success =>
        {
            await stream.DisposeAsync();
            if (success)
            {
                var done = new ContentValues();
                done.Put("is_pending", 0);
                resolver.Update(uri, done, null, null);
            }
            else
            {
                resolver.Delete(uri, null, null);
            }
        });
    }
}
