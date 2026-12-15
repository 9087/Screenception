using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Screenception.Core;

/// <summary>
/// 对一个 DXGI 输出做 Desktop Duplication 捕获。
/// 注意：DDA 对虚拟/间接显示输出是"条件可用"的，创建失败时必须回退到 WGC 或驱动直供帧。
/// </summary>
public sealed class DdaCapture : IDisposable
{
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);

    private readonly IDXGIAdapter1 _adapter;
    private readonly IDXGIOutput1 _output1;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;

    public DisplayOutput Output { get; }

    public ID3D11Device Device =>
        _device ?? throw new ObjectDisposedException(nameof(DdaCapture));

    public ID3D11DeviceContext Context =>
        _context ?? throw new ObjectDisposedException(nameof(DdaCapture));

    public FeatureLevel FeatureLevel { get; }

    public bool AcquiredFrame { get; private set; }

    /// <summary>最近一帧的指针位置/可见性/指针形状缓冲区大小。</summary>
    public OutduplPointerPosition LastPointerPosition { get; private set; }
    public uint LastPointerShapeBufferSize { get; private set; }

    public DdaCapture(DisplayOutput output)
    {
        Output = output;

        IDXGIAdapter1? adapter = null;
        IDXGIOutput1? output1 = null;
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIOutputDuplication? duplication = null;
        var featureLevel = FeatureLevel.Level_11_0;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            var ar = factory.EnumAdapters1((uint)output.AdapterIndex, out adapter);
            if (ar.Failure || adapter is null)
            {
                throw new InvalidOperationException($"枚举 adapter#{output.AdapterIndex} 失败 (0x{ar.Code:X8})");
            }

            var or = adapter.EnumOutputs((uint)output.OutputIndex, out var outputBase);
            if (or.Failure || outputBase is null)
            {
                throw new InvalidOperationException($"枚举 output#{output.OutputIndex} 失败 (0x{or.Code:X8})");
            }

            try
            {
                output1 = outputBase.QueryInterface<IDXGIOutput1>();
            }
            finally
            {
                outputBase.Dispose();
            }

            var dr = D3D11.D3D11CreateDevice(
                adapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 },
                out device,
                out featureLevel,
                out context);

            if (dr.Failure || device is null || context is null)
            {
                throw new InvalidOperationException($"D3D11CreateDevice 失败 (0x{dr.Code:X8})");
            }

            try
            {
                duplication = output1.DuplicateOutput(device);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "IDXGIOutput1::DuplicateOutput 失败。该输出可能是 DDA 拒绝的虚拟/间接显示输出，需回退 WGC。", ex);
            }

            _adapter = adapter;
            _output1 = output1;
            _device = device;
            _context = context;
            _duplication = duplication;
            FeatureLevel = featureLevel;
            adapter = null; output1 = null; device = null; context = null; duplication = null;
        }
        catch
        {
            // 构造失败时释放已经创建的 DXGI/D3D 对象，避免重试时泄漏设备/显存
            duplication?.Dispose();
            context?.Dispose();
            device?.Dispose();
            output1?.Dispose();
            adapter?.Dispose();
            throw;
        }
    }
    /// <summary>尝试取一帧。返回 false 表示在超时时间内没有新帧（桌面无变化），不是错误。</summary>
    public bool TryAcquire(int timeoutMs, out ID3D11Texture2D? texture, out IDXGIResource? resource, out OutduplFrameInfo frameInfo)
    {
        texture = null;
        resource = null;
        frameInfo = default;

        var duplication = _duplication ?? throw new ObjectDisposedException(nameof(DdaCapture));
        var result = duplication.AcquireNextFrame((uint)timeoutMs, out frameInfo, out var acquired);
        if (result.Failure)
        {
            acquired?.Dispose();
            if (result.Code == DxgiErrorWaitTimeout)
            {
                return false;
            }

            throw new InvalidOperationException($"AcquireNextFrame 失败 (0x{result.Code:X8})");
        }

        resource = acquired;
        LastPointerPosition = frameInfo.PointerPosition;
        LastPointerShapeBufferSize = frameInfo.PointerShapeBufferSize;
        if (resource is null)
        {
            return false;
        }

        try
        {
            texture = resource.QueryInterface<ID3D11Texture2D>();
            AcquiredFrame = true;
            return true;
        }
        catch
        {
            resource.Dispose();
            resource = null;
            throw;
        }
    }

    /// <summary>读取当前指针形状（仅在 PointerShapeBufferSize &gt; 0 时需要调用，表示形状变化）。</summary>
    public byte[]? TryReadPointerShape(out OutduplPointerShapeInfo shapeInfo)
    {
        shapeInfo = default;
        var duplication = _duplication ?? throw new ObjectDisposedException(nameof(DdaCapture));
        var size = (int)LastPointerShapeBufferSize;
        if (size <= 0)
        {
            return null;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var buffer = new byte[size];
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(buffer, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                var result = duplication.GetFramePointerShape((uint)size, handle.AddrOfPinnedObject(), out var required, out shapeInfo);
                if (result.Failure)
                {
                    return null;
                }

                if (required <= (uint)size)
                {
                    return buffer;
                }

                size = (int)required;
            }
            finally
            {
                handle.Free();
            }
        }

        return null;
    }

    public void ReleaseFrame()
    {
        if (!AcquiredFrame)
        {
            return;
        }

        try
        {
            _duplication?.ReleaseFrame();
        }
        catch
        {
            // 设备丢失时忽略，由上层重建
        }
        finally
        {
            AcquiredFrame = false;
        }
    }

    public void Dispose()
    {
        if (AcquiredFrame)
        {
            try { _duplication?.ReleaseFrame(); } catch { /* ignore */ }
            AcquiredFrame = false;
        }

        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _output1.Dispose();
        _adapter.Dispose();
    }
}


