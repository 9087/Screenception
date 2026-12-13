using System.Runtime.InteropServices;

namespace Screenception.Core;

/// <summary>把鼠标事件转发到虚拟屏桌面坐标（SendInput 绝对坐标）。</summary>
public static class InputForwarder
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int Dx, Dy; public uint MouseData, Flags, Time; public nint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public MouseInput Mouse; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);

    private const uint InputMouse = 0;
    private const uint Move = 0x0001, Absolute = 0x8000, VirtualDesk = 0x4000;
    private const uint LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010, MiddleDown = 0x0020, MiddleUp = 0x0040;
    private const int VkLeft = 0x01, VkRight = 0x02, VkMiddle = 0x04;

    private static void Send(params Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());

    public static void MoveTo(int x, int y)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        var nx = (int)Math.Round((x - vx) * 65535.0 / Math.Max(1, vw - 1));
        var ny = (int)Math.Round((y - vy) * 65535.0 / Math.Max(1, vh - 1));
        Send(new Input { Type = InputMouse, Mouse = new MouseInput { Dx = nx, Dy = ny, Flags = Move | Absolute | VirtualDesk } });
    }

    /// <summary>在当前位置按下鼠标。若物理按键没按住（例如程序化触发），补一个抬起形成单击。</summary>
    public static void Press(int button)
    {
        var (down, up, vk) = button switch
        {
            2 => (RightDown, RightUp, VkRight),
            3 => (MiddleDown, MiddleUp, VkMiddle),
            _ => (LeftDown, LeftUp, VkLeft),
        };
        var physicalDown = (GetAsyncKeyState(vk) & 0x8000) != 0;
        if (physicalDown)
        {
            Send(new Input { Type = InputMouse, Mouse = new MouseInput { Flags = down } });
        }
        else
        {
            Send(
                new Input { Type = InputMouse, Mouse = new MouseInput { Flags = down } },
                new Input { Type = InputMouse, Mouse = new MouseInput { Flags = up } });
        }
    }
}

