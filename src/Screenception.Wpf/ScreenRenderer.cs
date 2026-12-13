using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Screenception;

public sealed class ScreenRenderer : IDisposable
{
    private const string ScreenShader = """
        cbuffer Transform : register(b0) { float4 ScaleOffset; };
        Texture2D ScreenTex : register(t0);
        SamplerState LinearSampler : register(s0);
        struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        VSOut VSMain(uint id : SV_VertexID)
        {
            float2 quad[4] = { float2(-1,-1), float2(1,-1), float2(-1,1), float2(1,1) };
            float2 pos = quad[id];
            float2 uv = pos * 0.5 + 0.5;
            VSOut o;
            o.pos = float4(pos * ScaleOffset.xy + ScaleOffset.zw, 0.0, 1.0);
            o.uv = float2(uv.x, 1.0 - uv.y);
            return o;
        }
        float4 PSMain(VSOut i) : SV_TARGET { return ScreenTex.Sample(LinearSampler, i.uv); }
        """;

    private const string CursorShader = """
        cbuffer CursorRect : register(b0) { float4 Rect; };
        Texture2D CursorTex : register(t0);
        SamplerState PointSampler : register(s0);
        struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        VSOut VSCursor(uint id : SV_VertexID)
        {
            float2 corner[4] = { float2(0,0), float2(1,0), float2(0,1), float2(1,1) };
            float2 c = corner[id];
            VSOut o;
            o.pos = float4(Rect.xy + float2(c.x * Rect.z, -c.y * Rect.w), 0.0, 1.0);
            o.uv = c;
            return o;
        }
        float4 PSCursor(VSOut i) : SV_TARGET { return CursorTex.Sample(PointSampler, i.uv); }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct VectorConstants { public Vector4 Value; }

    public readonly record struct CursorDraw(bool Visible, int X, int Y);

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VertexShader _screenVs, _cursorVs;
    private readonly ID3D11PixelShader _screenPs, _cursorPs;
    private readonly ID3D11SamplerState _linearSampler, _pointSampler;
    private readonly ID3D11RasterizerState _rasterizer;
    private readonly ID3D11BlendState _alphaBlend;
    private readonly ID3D11Buffer _screenCb, _cursorCb;
    private ID3D11Texture2D? _frameTexture;
    private ID3D11ShaderResourceView? _frameView;
    private uint _frameWidth, _frameHeight;
    private Format _frameFormat;
    private ID3D11Texture2D? _cursorTexture;
    private ID3D11ShaderResourceView? _cursorView;
    private int _cursorWidth, _cursorHeight;
    private bool _hasCursorPixels;
    private bool _disposed;

    public bool HasFrame => _frameTexture is not null;
    public int SourceWidth => (int)_frameWidth;
    public int SourceHeight => (int)_frameHeight;

    public ScreenRenderer(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;
        _screenVs = device.CreateVertexShader(Compiler.Compile(ScreenShader, "VSMain", "s.hlsl", "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span, null);
        _screenPs = device.CreatePixelShader(Compiler.Compile(ScreenShader, "PSMain", "s.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span, null);
        _cursorVs = device.CreateVertexShader(Compiler.Compile(CursorShader, "VSCursor", "c.hlsl", "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span, null);
        _cursorPs = device.CreatePixelShader(Compiler.Compile(CursorShader, "PSCursor", "c.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span, null);
        _linearSampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never,
            MaxLOD = float.MaxValue,
        });
        _pointSampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never,
            MaxLOD = float.MaxValue,
        });
        _rasterizer = device.CreateRasterizerState(new RasterizerDescription { FillMode = FillMode.Solid, CullMode = CullMode.None, DepthClipEnable = true });
        _alphaBlend = device.CreateBlendState(new BlendDescription(Blend.SourceAlpha, Blend.InverseSourceAlpha));
        _screenCb = device.CreateBuffer(16, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
        _cursorCb = device.CreateBuffer(16, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
    }

    public void SetCursorShape(byte[]? bgra, int width, int height)
    {
        if (bgra is null || width <= 0 || height <= 0)
        {
            _hasCursorPixels = false;
            return;
        }

        if (_cursorTexture is null || _cursorWidth != width || _cursorHeight != height)
        {
            _cursorView?.Dispose();
            _cursorTexture?.Dispose();
            _cursorTexture = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            });
            _cursorView = _device.CreateShaderResourceView(_cursorTexture, null);
            _cursorWidth = width;
            _cursorHeight = height;
        }

        _context.UpdateSubresource(bgra, _cursorTexture, 0, 0, 0, null);
        _hasCursorPixels = true;
    }

    public void Render(ID3D11Texture2D source, ID3D11RenderTargetView renderTarget, int targetWidth, int targetHeight, CursorDraw cursor)
    {
        if (_disposed || targetWidth <= 0 || targetHeight <= 0) return;
        EnsureFrameTexture(source);
        _context.CopyResource(_frameTexture!, source);
        Draw(renderTarget, targetWidth, targetHeight, cursor);
    }

    /// <summary>没有新捕获帧时，用上一帧 + 新指针位置重绘（保证光标实时）。</summary>
    public void RenderBitmap(byte[] bgra, int bw, int bh, ID3D11RenderTargetView renderTarget, int targetWidth, int targetHeight)
    {
        if (_disposed || _rtvDummyGuard() || targetWidth <= 0 || targetHeight <= 0) return;
        if (_bitmapTexture is null || _bitmapWidth != bw || _bitmapHeight != bh)
        {
            _bitmapView?.Dispose();
            _bitmapTexture?.Dispose();
            _bitmapTexture = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)bw, Height = (uint)bh, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            });
            _bitmapView = _device.CreateShaderResourceView(_bitmapTexture, null);
            _bitmapWidth = bw;
            _bitmapHeight = bh;
        }
        _context.UpdateSubresource(bgra, _bitmapTexture, 0, 0, 0, null);

        var (scaleX, scaleY) = ComputeScale(bw, bh, targetWidth, targetHeight);
        _context.UpdateSubresource(new VectorConstants { Value = new Vector4(scaleX, scaleY, 0, 0) }, _screenCb, 0, 0, 0, null);
        _context.ClearRenderTargetView(renderTarget, new Color4(0.04f, 0.04f, 0.05f, 1f));
        _context.OMSetRenderTargets(renderTarget, null);
        _context.RSSetState(_rasterizer);
        _context.RSSetViewport(0f, 0f, targetWidth, targetHeight, 0f, 1f);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _context.VSSetShader(_screenVs);
        _context.PSSetShader(_screenPs);
        _context.VSSetConstantBuffer(0, _screenCb);
        _context.PSSetSampler(0, _linearSampler);
        _context.PSSetShaderResource(0, _bitmapView);
        _context.Draw(4, 0);
        _context.PSSetShaderResource(0, null);
    }

    private bool _rtvDummyGuard() => false;

    private ID3D11Texture2D? _bitmapTexture;
    private ID3D11ShaderResourceView? _bitmapView;
    private int _bitmapWidth, _bitmapHeight;

    public void RenderCached(ID3D11RenderTargetView renderTarget, int targetWidth, int targetHeight, CursorDraw cursor)
    {
        if (_disposed || _frameTexture is null || targetWidth <= 0 || targetHeight <= 0) return;
        Draw(renderTarget, targetWidth, targetHeight, cursor);
    }

    private void Draw(ID3D11RenderTargetView renderTarget, int targetWidth, int targetHeight, CursorDraw cursor)
    {
        var srcW = (int)_frameWidth;
        var srcH = (int)_frameHeight;
        var (scaleX, scaleY) = ComputeScale(srcW, srcH, targetWidth, targetHeight);
        _context.UpdateSubresource(new VectorConstants { Value = new Vector4(scaleX, scaleY, 0, 0) }, _screenCb, 0, 0, 0, null);
        _context.ClearRenderTargetView(renderTarget, new Color4(0, 0, 0, 1));
        _context.OMSetRenderTargets(renderTarget, null);
        _context.RSSetState(_rasterizer);
        _context.RSSetViewport(0f, 0f, targetWidth, targetHeight, 0f, 1f);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _context.VSSetShader(_screenVs);
        _context.PSSetShader(_screenPs);
        _context.VSSetConstantBuffer(0, _screenCb);
        _context.PSSetSampler(0, _linearSampler);
        _context.PSSetShaderResource(0, _frameView);
        _context.Draw(4, 0);
        _context.PSSetShaderResource(0, null);

        if (cursor.Visible && _hasCursorPixels && _cursorView is not null &&
            cursor.X > -_cursorWidth && cursor.Y > -_cursorHeight && cursor.X < srcW && cursor.Y < srcH)
        {
            var w = 2f * scaleX * _cursorWidth / srcW;
            var h = 2f * scaleY * _cursorHeight / srcH;
            var x = -scaleX + 2f * scaleX * cursor.X / srcW;
            var y = scaleY - 2f * scaleY * cursor.Y / srcH;
            _context.UpdateSubresource(new VectorConstants { Value = new Vector4(x, y, w, h) }, _cursorCb, 0, 0, 0, null);
            _context.OMSetBlendState(_alphaBlend, new Color4(0, 0, 0, 0), uint.MaxValue);
            _context.VSSetShader(_cursorVs);
            _context.PSSetShader(_cursorPs);
            _context.VSSetConstantBuffer(0, _cursorCb);
            _context.PSSetShaderResource(0, _cursorView);
            _context.PSSetSampler(0, _pointSampler);
            _context.Draw(4, 0);
            _context.PSSetShaderResource(0, null);
            _context.OMSetBlendState(null, new Color4(0, 0, 0, 0), uint.MaxValue);
        }
    }

    public static (float ScaleX, float ScaleY) ComputeScale(int srcW, int srcH, int dstW, int dstH)
    {
        var srcAspect = (double)srcW / srcH;
        var dstAspect = (double)dstW / dstH;
        return dstAspect > srcAspect ? ((float)(srcAspect / dstAspect), 1f) : (1f, (float)(dstAspect / srcAspect));
    }

    private void EnsureFrameTexture(ID3D11Texture2D source)
    {
        var desc = source.Description;
        if (_frameTexture is not null && _frameWidth == desc.Width && _frameHeight == desc.Height && _frameFormat == desc.Format) return;
        _frameView?.Dispose();
        _frameTexture?.Dispose();
        _frameTexture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        _frameView = _device.CreateShaderResourceView(_frameTexture, null);
        _frameWidth = desc.Width;
        _frameHeight = desc.Height;
        _frameFormat = desc.Format;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bitmapView?.Dispose(); _bitmapTexture?.Dispose();
        _cursorView?.Dispose(); _cursorTexture?.Dispose();
        _frameView?.Dispose(); _frameTexture?.Dispose();
        _cursorCb.Dispose(); _screenCb.Dispose(); _alphaBlend.Dispose(); _rasterizer.Dispose();
        _pointSampler.Dispose(); _linearSampler.Dispose();
        _cursorPs.Dispose(); _cursorVs.Dispose(); _screenPs.Dispose(); _screenVs.Dispose();
    }
}



