using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using Mira.Mobile.Core;

namespace Mira.Mobile.Platforms.Android;

public sealed class AndroidVideoPlayer : IVideoPlayer
{
    public void Play(BackupItemDto item)
    {
        var context = Platform.CurrentActivity ?? throw new InvalidOperationException("MIRA isn't open on screen.");
        context.StartActivity(new Intent(context, typeof(VideoPlayerActivity))
            .PutExtra(VideoPlayerActivity.FileId, item.FileId.ToString())
            .PutExtra(VideoPlayerActivity.FileSize, item.SizeBytes));
    }
}

/// <summary>
/// Full-screen player that streams from the PC. The data goes through MIRA's own client (certificate pinning and device
/// token) by way of a MediaDataSource, because Android's player can't check a pinned certificate itself.
/// </summary>
[Activity(Theme = "@android:style/Theme.Black.NoTitleBar.Fullscreen", Exported = false,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.ScreenLayout |
                           ConfigChanges.SmallestScreenSize | ConfigChanges.Density | ConfigChanges.UiMode | ConfigChanges.Keyboard)]
public sealed class VideoPlayerActivity : Activity, ISurfaceHolderCallback, MediaController.IMediaPlayerControl
{
    public const string FileId = "mira.file-id";
    public const string FileSize = "mira.file-size";

    private MediaPlayer? _player;
    private RemoteMediaSource? _source;
    private MediaController? _controls;
    private FrameLayout _root = null!;
    private SurfaceView _surface = null!;
    private global::Android.Widget.ProgressBar _busy = null!;
    private int _videoWidth, _videoHeight;
    private bool _prepared;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (!Guid.TryParse(Intent?.GetStringExtra(FileId), out var fileId) ||
            IPlatformApplication.Current?.Services.GetService<RemoteLibrary>() is not { } library)
        {
            Finish();
            return;
        }

        Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        var center = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center);
        _root = new FrameLayout(this);
        _surface = new SurfaceView(this);
        _busy = new global::Android.Widget.ProgressBar(this);
        _root.AddView(_surface, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent, GravityFlags.Center));
        _root.AddView(_busy, center);
        SetContentView(_root);
        _root.LayoutChange += (_, _) => _root.Post(FitVideo); // rotation
        _root.Click += (_, _) =>
        {
            if (_prepared)
            {
                _controls?.Show();
            }
        };
        _surface.Holder!.AddCallback(this);

        _player = new MediaPlayer();
        _player.SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Movie)!.Build());
        _player.VideoSizeChanged += (_, e) =>
        {
            (_videoWidth, _videoHeight) = (e.Width, e.Height);
            FitVideo();
        };
        _player.Prepared += (_, _) =>
        {
            _prepared = true;
            _busy.Visibility = ViewStates.Gone;
            _controls = new MediaController(this);
            _controls.SetMediaPlayer(this);
            _controls.SetAnchorView(_root);
            _controls.Enabled = true;
            Start();
            if (!IsFinishing)
            {
                _controls.Show();
            }
        };
        _player.Info += (_, e) =>
        {
            if (e.What == MediaInfo.BufferingStart)
            {
                _busy.Visibility = ViewStates.Visible;
            }
            else if (e.What is MediaInfo.BufferingEnd or MediaInfo.VideoRenderingStart)
            {
                _busy.Visibility = ViewStates.Gone;
            }
        };
        _player.Completion += (_, _) => _controls?.Show(0);
        _player.Error += (_, e) =>
        {
            e.Handled = true;
            Fail();
        };

        try
        {
            _source = new RemoteMediaSource(new RemoteFileReader(library, fileId, Intent!.GetLongExtra(FileSize, 0)));
            _player.SetDataSource(_source);
            _player.PrepareAsync();
        }
        catch (Exception ex) when (ex is Java.Lang.Throwable or IOException)
        {
            Fail();
        }
    }

    private void Fail()
    {
        if (IsFinishing)
        {
            return;
        }

        Toast.MakeText(this, "Can't play this video here. Check the connection to your PC, or use Open with to try another app.", ToastLength.Long)!.Show();
        Finish();
    }

    private void FitVideo()
    {
        if (_videoWidth == 0 || _videoHeight == 0 || _root.Width == 0 || _root.Height == 0)
        {
            return;
        }

        var scale = Math.Min((float)_root.Width / _videoWidth, (float)_root.Height / _videoHeight);
        var (width, height) = ((int)(_videoWidth * scale), (int)(_videoHeight * scale));
        var layout = _surface.LayoutParameters!;
        if (layout.Width != width || layout.Height != height)
        {
            (layout.Width, layout.Height) = (width, height);
            _surface.LayoutParameters = layout;
        }
    }

    protected override void OnPause()
    {
        Pause();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _controls?.Hide();
        _prepared = false;
        _source?.Close(); // first: unblocks a read that is waiting for the network
        _player?.Release();
        _player = null;
        base.OnDestroy();
    }

    public void SurfaceCreated(ISurfaceHolder holder) => _player?.SetDisplay(holder);

    public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height)
    {
    }

    public void SurfaceDestroyed(ISurfaceHolder holder) => _player?.SetDisplay(null);

    // MediaController's view of the player. It can still call in while the screen is closing.
    public int AudioSessionId => _player?.AudioSessionId ?? 0;
    public int BufferPercentage => 0;
    public int CurrentPosition => _prepared ? _player!.CurrentPosition : 0;
    public int Duration => _prepared ? _player!.Duration : 0;
    public bool IsPlaying => _prepared && _player!.IsPlaying;
    public bool CanPause() => true;
    public bool CanSeekBackward() => true;
    public bool CanSeekForward() => true;

    public void Pause()
    {
        if (IsPlaying)
        {
            _player!.Pause();
        }
    }

    public void SeekTo(int pos)
    {
        if (_prepared)
        {
            _player!.SeekTo(pos);
        }
    }

    public void Start()
    {
        if (_prepared)
        {
            _player!.Start();
        }
    }

    private sealed class RemoteMediaSource(RemoteFileReader reader) : MediaDataSource
    {
        public override long Size => reader.Size;

        public override int ReadAt(long position, byte[]? buffer, int offset, int size)
        {
            try
            {
                return reader.Read(position, buffer!, offset, size);
            }
            catch (Exception ex) when (ex is not Java.Lang.Throwable)
            {
                throw new Java.IO.IOException(ex.Message); // the only kind of failure the player understands
            }
        }

        public override void Close() => reader.Dispose();
    }
}
