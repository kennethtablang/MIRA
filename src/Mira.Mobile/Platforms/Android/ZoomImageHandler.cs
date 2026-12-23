using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Microsoft.Maui.Handlers;
using Mira.Mobile.Hud;
using ASize = Android.Util.Size;
using AView = Android.Views.View;

namespace Mira.Mobile.Platforms.Android;

public sealed class ZoomImageHandler() : ViewHandler<ZoomImage, ZoomImageView>(Mapper)
{
    private static readonly IPropertyMapper<ZoomImage, ZoomImageHandler> Mapper =
        new PropertyMapper<ZoomImage, ZoomImageHandler>(ViewMapper)
        {
            [nameof(ZoomImage.Path)] = (handler, view) => handler.PlatformView.Show(view.Path),
        };

    protected override ZoomImageView CreatePlatformView() => new(Context);

    protected override void ConnectHandler(ZoomImageView platformView)
    {
        base.ConnectHandler(platformView);
        platformView.Swiped = direction => VirtualView?.SendSwiped(direction);
        platformView.Tapped = () => VirtualView?.SendTapped();
        platformView.Failed = () => VirtualView?.SendFailed();
    }

    protected override void DisconnectHandler(ZoomImageView platformView)
    {
        platformView.Swiped = null;
        platformView.Tapped = null;
        platformView.Failed = null;
        platformView.Show(null);
        base.DisconnectHandler(platformView);
    }
}

/// <summary>ImageView with a matrix for zoom and pan. Decodes off the UI thread, scaled to what a GPU texture can hold.</summary>
public sealed class ZoomImageView : ImageView
{
    private const float MaxZoom = 6f;
    private const float DoubleTapZoom = 2.5f;
    private const int MaxSide = 4096;

    private readonly ScaleGestureDetector _pinch;
    private readonly GestureDetector _gestures;
    private readonly Matrix _matrix = new();
    private float _fit = 1f, _zoom = 1f, _x, _y;
    private int _loading;

    public ZoomImageView(Context context) : base(context)
    {
        SetScaleType(ScaleType.Matrix);
        _pinch = new ScaleGestureDetector(context, new PinchListener(this));
        _gestures = new GestureDetector(context, new TouchListener(this));
    }

    public Action<int>? Swiped { get; set; }
    public Action? Tapped { get; set; }
    public Action? Failed { get; set; }

    public async void Show(string? path)
    {
        var request = ++_loading; // UI thread only; a slower, older decode must not replace a newer photo
        if (path is null)
        {
            SetImageBitmap(null);
            return;
        }

        Bitmap? bitmap = null;
        try
        {
            bitmap = await Task.Run(() => ImageDecoder.DecodeBitmap(ImageDecoder.CreateSource(new Java.IO.File(path)), new Downscale()));
        }
        catch (Exception ex) when (ex is Java.Lang.Throwable or IOException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not decode {path}: {ex.Message}");
        }

        if (request != _loading)
        {
            return;
        }

        if (bitmap is null)
        {
            Failed?.Invoke();
            return;
        }

        SetImageBitmap(bitmap);
        Reset();
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        Reset();
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null)
        {
            return false;
        }

        _pinch.OnTouchEvent(e);
        if (!_pinch.IsInProgress)
        {
            _gestures.OnTouchEvent(e);
        }

        return true;
    }

    private void Reset()
    {
        if (Drawable is not { IntrinsicWidth: > 0, IntrinsicHeight: > 0 } d || Width == 0 || Height == 0)
        {
            return;
        }

        _fit = Math.Min((float)Width / d.IntrinsicWidth, (float)Height / d.IntrinsicHeight);
        _zoom = 1f;
        _x = _y = 0f;
        Apply();
    }

    private void ZoomBy(float factor, float focusX, float focusY)
    {
        var before = _zoom;
        _zoom = Math.Clamp(_zoom * factor, 1f, MaxZoom);
        var ratio = _zoom / before;
        _x = focusX - (focusX - _x) * ratio; // keep the point under the fingers still
        _y = focusY - (focusY - _y) * ratio;
        Apply();
    }

    private void PanBy(float dx, float dy)
    {
        _x -= dx;
        _y -= dy;
        Apply();
    }

    private void Apply()
    {
        if (Drawable is not { } d)
        {
            return;
        }

        var scale = _fit * _zoom;
        _x = Bound(_x, Width, d.IntrinsicWidth * scale);
        _y = Bound(_y, Height, d.IntrinsicHeight * scale);
        _matrix.Reset();
        _matrix.PostScale(scale, scale);
        _matrix.PostTranslate(_x, _y);
        ImageMatrix = _matrix;
        Invalidate();
    }

    /// <summary>Centres an image smaller than the view; otherwise keeps its edges from coming inside the view.</summary>
    private static float Bound(float offset, float view, float image) =>
        image <= view ? (view - image) / 2 : Math.Clamp(offset, view - image, 0);

    private sealed class PinchListener(ZoomImageView owner) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        public override bool OnScale(ScaleGestureDetector detector)
        {
            owner.ZoomBy(detector.ScaleFactor, detector.FocusX, detector.FocusY);
            return true;
        }
    }

    private sealed class TouchListener(ZoomImageView owner) : GestureDetector.SimpleOnGestureListener
    {
        public override bool OnDown(MotionEvent e) => true;

        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            owner.Tapped?.Invoke();
            return true;
        }

        public override bool OnDoubleTap(MotionEvent e)
        {
            owner.ZoomBy(owner._zoom > 1.05f ? 1 / owner._zoom : DoubleTapZoom, e.GetX(), e.GetY());
            return true;
        }

        public override bool OnScroll(MotionEvent? e1, MotionEvent e2, float distanceX, float distanceY)
        {
            if (owner._zoom > 1.05f)
            {
                owner.PanBy(distanceX, distanceY);
            }

            return true;
        }

        public override bool OnFling(MotionEvent? e1, MotionEvent e2, float velocityX, float velocityY)
        {
            if (owner._zoom <= 1.05f && Math.Abs(velocityX) > Math.Abs(velocityY) * 1.5f)
            {
                owner.Swiped?.Invoke(velocityX < 0 ? 1 : -1);
            }

            return true;
        }
    }

    private sealed class Downscale : Java.Lang.Object, ImageDecoder.IOnHeaderDecodedListener
    {
        public void OnHeaderDecoded(ImageDecoder decoder, ImageDecoder.ImageInfo info, ImageDecoder.Source source)
        {
            ASize size = info.Size;
            var longest = Math.Max(size.Width, size.Height);
            if (longest > MaxSide)
            {
                var scale = (double)MaxSide / longest;
                decoder.SetTargetSize(Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
            }
        }
    }
}
