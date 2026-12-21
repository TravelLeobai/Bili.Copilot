using System.Diagnostics;
using ComputeSharp.D2D1;
using ComputeSharp.D2D1.Interop;
using RifeWinMlBench;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

unsafe
{
    Console.WriteLine("=== ComputeSharp.D2D1 1920x1080 Warp+Blend GPU Benchmark ===");

    var d3dResult = D3D11.D3D11CreateDevice(
        null,
        DriverType.Hardware,
        DeviceCreationFlags.BgraSupport,
        [Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0],
        out ID3D11Device? d3dDevice,
        out _,
        out ID3D11DeviceContext? d3dContext);

    if (d3dResult.Failure || d3dDevice is null || d3dContext is null)
    {
        Console.WriteLine($"D3D11CreateDevice failed: {d3dResult}");
        return;
    }

    using var dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
    using var adapter = dxgiDevice.GetAdapter();
    Console.WriteLine($"GPU: {adapter.Description.Description.Trim()}");

    using var d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
    D2D1PixelShaderEffect.RegisterForD2D1Factory1<RifeWarpBlendShader>((void*)d2dFactory.NativePointer, out var effectId);

    using var d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
    using var dc = d2dDevice.CreateDeviceContext(DeviceContextOptions.None);

    ID2D1Bitmap1 CreateGpuBitmap(int w, int h, Format fmt, BitmapOptions opts = BitmapOptions.None)
    {
        var texDesc = new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | ((opts & BitmapOptions.Target) != 0 ? BindFlags.RenderTarget : BindFlags.None),
        };
        using var tex = d3dDevice.CreateTexture2D(texDesc);
        using var surf = tex.QueryInterface<IDXGISurface>();
        var bmpProps = new BitmapProperties1(new PixelFormat(fmt, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, opts);
        return dc.CreateBitmapFromDxgiSurface(surf, bmpProps);
    }

    using var frame0 = CreateGpuBitmap(1920, 1080, Format.B8G8R8A8_UNorm);
    using var frame1 = CreateGpuBitmap(1920, 1080, Format.B8G8R8A8_UNorm);
    using var flow = CreateGpuBitmap(1280, 736, Format.R32G32B32A32_Float);
    using var mask = CreateGpuBitmap(1280, 736, Format.R32G32B32A32_Float);
    using var target = CreateGpuBitmap(1920, 1080, Format.B8G8R8A8_UNorm, BitmapOptions.Target);

    using var effect = new ID2D1Effect(dc.CreateEffect(effectId));
    effect.SetInput(0, frame0, true);
    effect.SetInput(1, frame1, true);
    effect.SetInput(2, flow, true);
    effect.SetInput(3, mask, true);

    var shader = new RifeWarpBlendShader(1920f / 1280f, 1080f / 736f, 1280f / 1920f, 736f / 1080f);
    D2D1PixelShaderEffect.SetConstantBufferForD2D1Effect((void*)effect.NativePointer, shader);

    using var eventQuery = d3dDevice.CreateQuery(new QueryDescription(QueryType.Event));

    void RunOnce()
    {
        dc.Target = target;
        dc.BeginDraw();
        dc.DrawImage(effect, Vortice.Direct2D1.InterpolationMode.Linear, CompositeMode.SourceCopy);
        dc.EndDraw();
        d3dContext.End(eventQuery);
        d3dContext.Flush();
        while (!d3dContext.GetData(eventQuery, out uint done) || done == 0)
        {
            // spin-wait for exact GPU completion
        }
    }

    for (var i = 0; i < 10; i++)
    {
        RunOnce();
    }

    var times = new List<double>();
    for (var i = 0; i < 50; i++)
    {
        var sw = Stopwatch.StartNew();
        RunOnce();
        sw.Stop();
        times.Add(sw.Elapsed.TotalMilliseconds);
    }

    times.Sort();
    Console.WriteLine($"ComputeSharp.D2D1 1080p Warp+Blend: P50={times[times.Count / 2]:F3} ms  Min={times[0]:F3} ms  P95={times[(int)(times.Count * 0.95)]:F3} ms");
}
