using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace DanteIntercom;

[Flags]
public enum HotkeyMods
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4,
    Win = 8,
}

/// <summary>Горячая клавиша: основная клавиша (виртуальный код, включая кнопки мыши 4/5/колесо) + модификаторы.</summary>
public sealed class Hotkey
{
    public int Vk { get; set; }
    public HotkeyMods Mods { get; set; }

    public static Hotkey None => new() { Vk = 0, Mods = HotkeyMods.None };

    [JsonIgnore] public bool IsEmpty => Vk == 0;

    public bool SameAs(Hotkey o) => o != null && o.Vk == Vk && o.Mods == Mods;

    public override string ToString()
    {
        if (IsEmpty) return "—";
        var parts = new List<string>();
        if (Mods.HasFlag(HotkeyMods.Ctrl)) parts.Add("Ctrl");
        if (Mods.HasFlag(HotkeyMods.Shift)) parts.Add("Shift");
        if (Mods.HasFlag(HotkeyMods.Alt)) parts.Add("Alt");
        if (Mods.HasFlag(HotkeyMods.Win)) parts.Add("Win");
        parts.Add(KeyName(Vk));
        return string.Join("+", parts);
    }

    public static string KeyName(int vk)
    {
        switch (vk)
        {
            case 0x04: return "Мышь: колесо";
            case 0x05: return "Мышь: кнопка 4";
            case 0x06: return "Мышь: кнопка 5";
            case 0xA0: return "Левый Shift";
            case 0xA1: return "Правый Shift";
            case 0xA2: return "Левый Ctrl";
            case 0xA3: return "Правый Ctrl";
            case 0xA4: return "Левый Alt";
            case 0xA5: return "Правый Alt";
            case 0x5B: return "Левый Win";
            case 0x5C: return "Правый Win";
            case 0x20: return "Пробел";
            case 0x0D: return "Enter";
            case 0x2D: return "Insert";
            case 0x2E: return "Delete";
            case 0x24: return "Home";
            case 0x23: return "End";
            case 0x21: return "PageUp";
            case 0x22: return "PageDown";
            case 0x13: return "Pause";
            case 0x91: return "ScrollLock";
            case 0x14: return "CapsLock";
            case 0x90: return "NumLock";
            case 0xC0: return "`";
        }
        if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
        var k = (Keys)vk;
        var s = k.ToString();
        if (s.StartsWith("D") && s.Length == 2 && char.IsDigit(s[1])) return s.Substring(1);
        return s switch
        {
            "Multiply" => "Num *",
            "Add" => "Num +",
            "Subtract" => "Num -",
            "Divide" => "Num /",
            "Decimal" => "Num .",
            "Oemcomma" => ",",
            "OemPeriod" => ".",
            "OemMinus" => "-",
            "Oemplus" => "=",
            _ => s,
        };
    }

    public static bool IsModifierVk(int vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;

    public static HotkeyMods ModOf(int vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => HotkeyMods.Shift,
        0x11 or 0xA2 or 0xA3 => HotkeyMods.Ctrl,
        0x12 or 0xA4 or 0xA5 => HotkeyMods.Alt,
        0x5B or 0x5C => HotkeyMods.Win,
        _ => HotkeyMods.None,
    };
}

/// <summary>
/// Глобальный перехват клавиатуры и дополнительных кнопок мыши (низкоуровневые хуки).
/// Работает, даже когда окно программы не в фокусе, и даёт события нажатия И отпускания —
/// это нужно для PTT «пока держишь».
/// </summary>
public sealed class GlobalInputHook : IDisposable
{
    public delegate bool KeyEventHandler(int vk, bool down);

    /// <summary>Вызывается на UI-потоке. Возврат true — «съесть» событие (не передавать другим программам).</summary>
    public event KeyEventHandler KeyEvent;

    private IntPtr _kbHook = IntPtr.Zero, _mouseHook = IntPtr.Zero;
    private readonly HookProc _kbProc, _mouseProc;
    private readonly HashSet<int> _down = new();

    public GlobalInputHook()
    {
        _kbProc = KeyboardProc;
        _mouseProc = MouseProc;
        var hMod = GetModuleHandle(Process.GetCurrentProcess().MainModule?.ModuleName);
        _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, hMod, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
    }

    public bool IsInstalled => _kbHook != IntPtr.Zero;

    public HotkeyMods CurrentMods
    {
        get
        {
            var m = HotkeyMods.None;
            foreach (var vk in _down) m |= Hotkey.ModOf(vk);
            return m;
        }
    }

    public bool IsDown(int vk) => _down.Contains(vk);

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)data.vkCode;
            bool down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool up = msg == WM_KEYUP || msg == WM_SYSKEYUP;
            if (down || up)
            {
                bool eat = Dispatch(vk, down);
                if (eat) return (IntPtr)1;
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            int vk = 0; bool down = false;
            switch (msg)
            {
                case WM_MBUTTONDOWN: vk = 0x04; down = true; break;
                case WM_MBUTTONUP: vk = 0x04; down = false; break;
                case WM_XBUTTONDOWN:
                case WM_XBUTTONUP:
                    {
                        var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                        int xb = (int)((data.mouseData >> 16) & 0xFFFF);
                        vk = xb == 1 ? 0x05 : 0x06;
                        down = msg == WM_XBUTTONDOWN;
                        break;
                    }
            }
            if (vk != 0)
            {
                bool eat = Dispatch(vk, down);
                if (eat) return (IntPtr)1;
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private bool Dispatch(int vk, bool down)
    {
        bool repeat = false;
        if (down) repeat = !_down.Add(vk);
        else _down.Remove(vk);
        if (repeat)
        {
            // Автоповтор: событие не отдаём наверх, но если клавиша назначена и «съедается» — продолжаем съедать.
            return KeyRepeatEaten?.Invoke(vk) ?? false;
        }
        try { return KeyEvent?.Invoke(vk, down) ?? false; }
        catch { return false; }
    }

    /// <summary>Спрашивает, нужно ли «съедать» автоповтор клавиши.</summary>
    public Func<int, bool> KeyRepeatEaten;

    public void Dispose()
    {
        if (_kbHook != IntPtr.Zero) { UnhookWindowsHookEx(_kbHook); _kbHook = IntPtr.Zero; }
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
    }

    // ---- WinAPI ----
    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
    private const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const int WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208, WM_XBUTTONDOWN = 0x020B, WM_XBUTTONUP = 0x020C;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);
}
