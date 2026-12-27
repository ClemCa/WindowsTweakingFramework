using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;

namespace WindowsTweakingFramework.Rendering;

internal sealed partial class BarRenderer
{
    // Screen threads share devices but own their contexts and swap chains.
    private sealed class Devices
    {
        private static readonly Lock Gate = new();
        private static readonly bool ForceWarp = Environment.GetEnvironmentVariable("WTF_SOFTWARE_RENDERING") == "1";
        private static Devices? hardware, software;
        private readonly Stack<IDisposable> resources = new();
        private int users;

        internal readonly ID3D11Device Graphics;
        internal readonly IDXGIDevice Dxgi;
        internal readonly ID2D1Device Drawing;
        internal readonly ID2D1Multithread Multithread;
        internal readonly IDWriteFactory Write;

        private Devices(bool warp)
        {
            try
            {
                const DeviceCreationFlags flags = DeviceCreationFlags.BgraSupport;
                if (warp || D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, null, out var device).Failure || device == null)
                    device = D3D11.D3D11CreateDevice(DriverType.Warp, flags);
                Graphics = Own(device);
                Dxgi = Own(device.QueryInterface<IDXGIDevice>());
                Drawing = Own(D2D1.D2D1CreateDevice(Dxgi, new CreationProperties
                {
                    ThreadingMode = ThreadingMode.MultiThreaded
                }));
                using var factory = Drawing.Factory;
                Multithread = Own(factory.QueryInterface<ID2D1Multithread>());
                Write = Own(DWrite.DWriteCreateFactory<IDWriteFactory>());
            }
            catch
            {
                DisposeResources();
                throw;
            }
        }

        internal static Devices Acquire(bool warp)
        {
            warp |= ForceWarp;
            lock (Gate)
            {
                ref Devices? current = ref (warp ? ref software : ref hardware);
                if (current == null || current.Graphics.DeviceRemovedReason.Failure) current = new(warp);
                current.users++;
                return current;
            }
        }

        internal void Release()
        {
            lock (Gate)
            {
                if (--users != 0) return;
                if (hardware == this) hardware = null;
                if (software == this) software = null;
            }
            DisposeResources();
        }

        private T Own<T>(T resource) where T : IDisposable
        {
            resources.Push(resource);
            return resource;
        }

        private void DisposeResources()
        {
            while (resources.TryPop(out var resource)) resource.Dispose();
        }
    }
}
