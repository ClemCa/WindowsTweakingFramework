using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Interface;
using AlphaMode = Vortice.DCommon.AlphaMode;
using PixelFormat = Vortice.DCommon.PixelFormat;

namespace WindowsTaskbarFramework.Core.Renderer;

/// <summary>
/// Owns one transparent bar surface. Create, draw and dispose on the same screen thread.
/// Pass a WS_EX_NOREDIRECTIONBITMAP window, or zero for an offscreen surface.
/// Recreate when the physical size, DPI or graphics device changes.
/// </summary>
public sealed partial class BarRenderer : IDisposable
{
    private readonly Thread owner = Thread.CurrentThread;
    private readonly Stack<IDisposable> resources = new();
    private readonly ID2D1DeviceContext context;
    private readonly ID2D1SolidColorBrush brush;
    private readonly IDWriteFactory write;
    private readonly IDXGISwapChain1? swapChain;
    private readonly IDCompositionDevice? composition;
    private readonly IDCompositionVisual? visual;
    private readonly ID2D1Bitmap1 target;
    private readonly MonitorContext monitor;
    private readonly SizeI size;
    private readonly float scale;
    private bool disposed;

    public BarRenderer(nint window, DrawChain bar, bool software = false)
        : this(window, bar, software, true) { }

    internal BarRenderer(nint window, DrawChain bar, bool software, bool aboveChildren)
    {
        monitor = bar.Monitor;
        VerifyAccess();
        scale = bar.Scale;
        size = new(checked((int)MathF.Ceiling(bar.Bounds.Width * scale)),
                   checked((int)MathF.Ceiling(bar.Bounds.Height * scale)));
        if (size.Width <= 0 || size.Height <= 0) throw new ArgumentOutOfRangeException(nameof(bar));
        try
        {
            const DeviceCreationFlags flags = DeviceCreationFlags.BgraSupport;
            if (software || D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, null, out var device).Failure || device == null)
                device = D3D11.D3D11CreateDevice(DriverType.Warp, flags);
            Own(device);
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            using var d2d = D2D1.D2D1CreateDevice(dxgi, null);
            context = Own(d2d.CreateDeviceContext());
            write = Own(DWrite.DWriteCreateFactory<IDWriteFactory>());
            brush = Own(context.CreateSolidColorBrush(new Color4(1, 1, 1, 1)));
            float dpi = 96 * scale;
            var properties = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm,
                AlphaMode.Premultiplied), dpi, dpi, BitmapOptions.Target | BitmapOptions.CannotDraw);
            if (window == 0)
                target = Own(context.CreateBitmap(size, properties));
            else
            {
                using var adapter = dxgi.GetAdapter();
                using var factory = adapter.GetParent<IDXGIFactory2>();
                var description = new SwapChainDescription1((uint)size.Width, (uint)size.Height,
                    Format.B8G8R8A8_UNorm, false, Usage.RenderTargetOutput, 2, Scaling.Stretch,
                    SwapEffect.FlipSequential, Vortice.DXGI.AlphaMode.Premultiplied, SwapChainFlags.None);
                swapChain = Own(factory.CreateSwapChainForComposition(device, description, null));
                using var buffer = swapChain.GetBuffer<IDXGISurface>(0);
                target = Own(context.CreateBitmapFromDxgiSurface(buffer, properties));
                composition = Own(DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgi));
                composition.CreateTargetForHwnd(window, aboveChildren, out var root).CheckError();
                Own(root);
                visual = Own(composition.CreateVisual());
                visual.SetContent(swapChain).CheckError();
                root.SetRoot(visual).CheckError();
                composition.Commit().CheckError();
            }
            context.Target = target;
            context.Dpi = new(dpi, dpi);
            context.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // The HWND clips the translated swap chain. DWM samples the curve at display
    // refresh rate, independently of Explorer's location events and widget draws.
    internal void Slide(Edge edge, float from, float to, float seconds)
    {
        VerifyAccess();
        bool horizontal = edge is Edge.Left or Edge.Right;
        float distance = (horizontal ? size.Width : size.Height) * (edge is Edge.Left or Edge.Top ? -1 : 1);
        visual!.SetOffsetX(0f).CheckError();
        visual.SetOffsetY(0f).CheckError();
        if (seconds <= 0)
        {
            if (horizontal) visual.SetOffsetX(distance * to).CheckError();
            else visual.SetOffsetY(distance * to).CheckError();
        }
        else
        {
            composition!.CreateAnimation(out var animation).CheckError();
            using (animation)
            {
                float delta = distance * (to - from);
                animation.AddCubic(0, distance * from, 2 * delta / seconds,
                    -delta / (seconds * seconds), 0).CheckError();
                animation.End(seconds, distance * to).CheckError();
                if (horizontal) visual.SetOffsetX(animation).CheckError();
                else visual.SetOffsetY(animation).CheckError();
            }
        }
        composition!.Commit().CheckError();
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        resources.Push(resource);
        return resource;
    }

    private void VerifyAccess()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (owner != Thread.CurrentThread || monitor.Worker is { } worker && !worker.CheckAccess())
            throw new InvalidOperationException("Use the renderer on its owning screen thread.");
    }

    /// <summary>Submit all visible batches in paint order, only when invalidated. Empty clears the bar.</summary>
    public void Render(DrawChain bar, IReadOnlyList<DrawBatch> batches)
    {
        VerifyAccess();
        if (monitor != bar.Monitor || scale != bar.Scale ||
            size.Width != MathF.Ceiling(bar.Bounds.Width * scale) ||
            size.Height != MathF.Ceiling(bar.Bounds.Height * scale))
            throw new ArgumentException("Recreate the renderer for this allocation.", nameof(bar));

        context.BeginDraw();
        try
        {
            context.Clear(new Color4(0, 0, 0, 0));
            for (int i = 0; i < batches.Count; i++) DrawBatch(bar, batches[i], target);
        }
        finally
        {
            var result = context.EndDraw();
            layouts.EndFrame();
            gradients.EndFrame();
            images.EndFrame();
            result.CheckError();
        }
        // Flip sequential: allow DWM to take the newest update on the next refresh.
        swapChain?.Present(0, PresentFlags.None).CheckError();
    }

    public void Dispose()
    {
        if (disposed) return;
        VerifyAccess();
        disposed = true;
        images.Dispose();
        gradients.Dispose();
        layouts.Dispose();
        while (resources.TryPop(out var resource)) resource.Dispose();
    }
}
