using System;
using SDL3;

namespace SandSim.App;

/// <summary>
/// Streaming SDL texture backed by a <see cref="SimFramebuffer"/>.
/// Recreates the texture if the buffer size changes.
/// </summary>
internal sealed class ViewportTexture : IDisposable
{
    private readonly nint _renderer;
    private nint _texture;
    private int _width;
    private int _height;

    /// <summary>Where the texture was last drawn, in window pixels (X, Y, W, H). W = 0 if never drawn.</summary>
    public System.Numerics.Vector4 LastDestRect { get; private set; }

    public ViewportTexture(nint renderer)
    {
        if (renderer == 0)
            throw new ArgumentNullException(nameof(renderer));
        _renderer = renderer;
    }

    public void Upload(SimFramebuffer framebuffer)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        EnsureSize(framebuffer.Width, framebuffer.Height);
        if (!SDL.UpdateTexture(_texture, IntPtr.Zero, framebuffer.Pixels, framebuffer.Stride))
            throw new InvalidOperationException($"SDL_UpdateTexture failed: {SDL.GetError()}");
    }

    /// <summary>
    /// The letterboxed dest (zoom 1, no pan): integer scale when the window is
    /// large enough. W = 0 if the texture isn't ready.
    /// </summary>
    public System.Numerics.Vector4 FitRect(int windowWidth, int windowHeight)
    {
        if (_width == 0 || _height == 0)
            return default;
        float scale = Math.Min((float)windowWidth / _width, (float)windowHeight / _height);
        if (scale >= 1f)
            scale = MathF.Floor(scale);
        if (scale <= 0f)
            return default;
        float w = _width * scale, h = _height * scale;
        return new System.Numerics.Vector4((windowWidth - w) * 0.5f, (windowHeight - h) * 0.5f, w, h);
    }

    /// <summary>
    /// Letterbox the framebuffer into the window, then apply zoom (around the
    /// fitted centre) and pan in window pixels. Nearest-neighbour always.
    /// </summary>
    public void BlitToWindow(int windowWidth, int windowHeight, float zoom = 1f, float panX = 0f, float panY = 0f)
    {
        if (_texture == 0)
            return;
        var fit = FitRect(windowWidth, windowHeight);
        if (fit.Z <= 0 || fit.W <= 0)
            return;
        zoom = Math.Max(zoom, 1e-4f);
        float w = fit.Z * zoom, h = fit.W * zoom;
        var dst = new SDL.FRect
        {
            X = fit.X + (fit.Z - w) * 0.5f + panX,
            Y = fit.Y + (fit.W - h) * 0.5f + panY,
            W = w,
            H = h
        };
        LastDestRect = new System.Numerics.Vector4(dst.X, dst.Y, dst.W, dst.H);
        SDL.RenderTexture(_renderer, _texture, IntPtr.Zero, in dst);
    }

    public void Dispose()
    {
        DestroyTexture();
        GC.SuppressFinalize(this);
    }

    private void EnsureSize(int width, int height)
    {
        if (_texture != 0 && _width == width && _height == height)
            return;

        DestroyTexture();
        _texture = SDL.CreateTexture(
            _renderer,
            SDL.PixelFormat.ABGR8888,
            SDL.TextureAccess.Streaming,
            width,
            height);
        if (_texture == 0)
            throw new InvalidOperationException($"SDL_CreateTexture failed: {SDL.GetError()}");

        SDL.SetTextureScaleMode(_texture, SDL.ScaleMode.Nearest);
        _width = width;
        _height = height;
    }

    private void DestroyTexture()
    {
        if (_texture != 0)
        {
            SDL.DestroyTexture(_texture);
            _texture = 0;
        }
        _width = 0;
        _height = 0;
    }
}
