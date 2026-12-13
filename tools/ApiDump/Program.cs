using System;
using System.Linq;
using System.Reflection;
using Vortice.Direct3D11;

var asm11 = typeof(ID3D11Device).Assembly;
var asmDxgi = typeof(Vortice.DXGI.IDXGISwapChain1).Assembly;
var asmMath = typeof(Vortice.Mathematics.Box).Assembly;
var asmD3D = typeof(Vortice.D3DCompiler.Compiler).Assembly;
var asmBlob = typeof(Vortice.Direct3D.Blob).Assembly;

void Methods(Type? t, string[] names)
{
    if (t == null) { Console.WriteLine("  <null type>"); return; }
    foreach (var m in t.GetMethods().Where(m => names.Contains(m.Name)))
        Console.WriteLine("  M " + m);
}
void Fields(Type? t)
{
    if (t == null) { Console.WriteLine("  <null type>"); return; }
    foreach (var f in t.GetFields())
        Console.WriteLine("  F " + f.FieldType + " " + f.Name);
}

Console.WriteLine("### D3DCompiler.Compiler static methods");
var compiler = asmD3D.GetType("Vortice.D3DCompiler.Compiler");
foreach (var m in compiler!.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name is "Compile" or "CompileFromFile" or "ReadFileToBlob"))
    Console.WriteLine("  M " + m);
Console.WriteLine("### Blob members");
var blob = asmBlob.GetType("Vortice.Direct3D.Blob");
foreach (var m in blob!.GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.Name is "AsSpan" or "AsBytes" or "Buffer" or "Pointer" or "Length"))
    Console.WriteLine("  M " + m);
foreach (var p in blob.GetProperties()) Console.WriteLine("  P " + p.PropertyType + " " + p.Name);

Console.WriteLine("### ID3D11Device shader/buffer creation");
var dev = asm11.GetType("Vortice.Direct3D11.ID3D11Device")!;
Methods(dev, new[] { "CreateVertexShader", "CreatePixelShader", "CreateSamplerState", "CreateBuffer", "CreateShaderResourceView" });

Console.WriteLine("### ID3D11DeviceContext set/draw");
var ctx = asm11.GetType("Vortice.Direct3D11.ID3D11DeviceContext")!;
Methods(ctx, new[] { "PSSetShader", "PSSetShaderResource", "PSSetSampler", "VSSetShader", "VSSetConstantBuffer", "OMSetRenderTargets", "RSSetViewport", "IASetPrimitiveTopology", "Draw", "UpdateSubresource", "Flush" });

Console.WriteLine("### SamplerDescription fields");
Fields(asm11.GetType("Vortice.Direct3D11.SamplerDescription"));
Console.WriteLine("### BufferDescription fields");
Fields(asm11.GetType("Vortice.Direct3D11.BufferDescription"));
Console.WriteLine("### Viewport ctors");
foreach (var c in asmMath.GetType("Vortice.Mathematics.Viewport")!.GetConstructors())
    Console.WriteLine("  C " + c);
Console.WriteLine("### Texture2DDescription fields");
Fields(asm11.GetType("Vortice.Direct3D11.Texture2DDescription"));

