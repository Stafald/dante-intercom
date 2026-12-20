namespace DanteIntercom;

/// <summary>
/// Логика одной кнопки разговора.
/// Авто-режим как на панелях Riedel: короткое нажатие — фиксация (латч), удержание — разговор пока держишь.
/// </summary>
public sealed class PttKey
{
    public bool Active { get; private set; }
    public bool Latched { get; private set; }
    private long _downTick;
    private bool _pressed;
    private bool _releaseOnUp;

    public event Action Changed;

    public void Press(PttMode mode)
    {
        if (_pressed) return;
        _pressed = true;
        _downTick = Environment.TickCount64;
        switch (mode)
        {
            case PttMode.Momentary:
                Set(true, false);
                _releaseOnUp = true;
                break;
            case PttMode.Latch:
                if (Active) { Set(false, false); }
                else { Set(true, true); }
                _releaseOnUp = false;
                break;
            default:
                if (Latched) { Set(false, false); _releaseOnUp = false; }
                else { Set(true, false); _releaseOnUp = true; }
                break;
        }
    }

    public void Release(PttMode mode, int tapMs)
    {
        if (!_pressed) return;
        _pressed = false;
        if (!_releaseOnUp) return;
        if (mode == PttMode.Auto && Environment.TickCount64 - _downTick < tapMs)
            Set(true, true);   // короткое нажатие — фиксируем
        else
            Set(false, false); // отпустили после удержания
    }

    public void Reset()
    {
        _pressed = false;
        Set(false, false);
    }

    private void Set(bool active, bool latched)
    {
        if (Active == active && Latched == latched) return;
        Active = active; Latched = latched;
        Changed?.Invoke();
    }
}

public enum HotkeyAction { Talk, Reply, ClearAll }

/// <summary>Сопоставляет нажатия глобальных клавиш с действиями интеркома и умеет «слушать» новую клавишу для назначения.</summary>
public sealed class HotkeyRouter
{
    private readonly GlobalInputHook _hook;
    private readonly Func<AppSettings> _settings;
    private readonly Func<IReadOnlyList<Hotkey>> _keys;
    private readonly Dictionary<int, List<(HotkeyAction action, int index)>> _held = new();

    public event Action<HotkeyAction, int, bool> ActionEvent;

    // --- Режим назначения клавиши ---
    private Action<Hotkey> _captureCallback;
    private bool _captureSawNonMod;
    private readonly HashSet<int> _captureModsSeen = new();
    public bool Capturing => _captureCallback != null;

    public HotkeyRouter(GlobalInputHook hook, Func<AppSettings> settings, Func<IReadOnlyList<Hotkey>> keys)
    {
        _hook = hook;
        _settings = settings;
        _keys = keys;
        _hook.KeyEvent += OnKey;
        _hook.KeyRepeatEaten = vk => _settings().SuppressHotkeys && _held.ContainsKey(vk);
    }

    /// <summary>Ждёт следующее нажатие. callback(null) — отмена (Esc), Hotkey.None — очистить (Backspace/Delete).</summary>
    public void BeginCapture(Action<Hotkey> callback)
    {
        _captureCallback = callback;
        _captureSawNonMod = false;
        _captureModsSeen.Clear();
    }

    public void CancelCapture() => _captureCallback = null;

    /// <summary>Сбросить удерживаемые клавиши (при смене набора клавиш).</summary>
    public void ResetHeld() => _held.Clear();

    private void FinishCapture(Hotkey hk)
    {
        var cb = _captureCallback;
        _captureCallback = null;
        cb?.Invoke(hk);
    }

    private bool OnKey(int vk, bool down)
    {
        if (_captureCallback != null)
            return HandleCapture(vk, down);

        var s = _settings();
        if (down)
        {
            var mods = _hook.CurrentMods & ~Hotkey.ModOf(vk);
            var list = new List<(HotkeyAction, int)>();
            var keys = _keys() ?? Array.Empty<Hotkey>();
            for (int i = 0; i < keys.Count; i++)
                if (Match(keys[i], vk, mods)) list.Add((HotkeyAction.Talk, i));
            if (Match(s.ReplyHotkey, vk, mods)) list.Add((HotkeyAction.Reply, -1));
            if (Match(s.ClearAllHotkey, vk, mods)) list.Add((HotkeyAction.ClearAll, -1));
            if (list.Count == 0) return false;
            _held[vk] = list;
            foreach (var (a, i) in list) ActionEvent?.Invoke(a, i, true);
            return s.SuppressHotkeys;
        }
        else
        {
            if (!_held.Remove(vk, out var list)) return false;
            foreach (var (a, i) in list) ActionEvent?.Invoke(a, i, false);
            return s.SuppressHotkeys;
        }
    }

    private static bool Match(Hotkey hk, int vk, HotkeyMods mods) =>
        hk != null && !hk.IsEmpty && hk.Vk == vk && hk.Mods == mods;

    private bool HandleCapture(int vk, bool down)
    {
        if (down)
        {
            if (vk == 0x1B) { FinishCapture(null); return true; }               // Esc — отмена
            if (vk == 0x08 || vk == 0x2E) { FinishCapture(Hotkey.None); return true; } // Backspace/Delete — очистить
            if (Hotkey.IsModifierVk(vk)) { _captureModsSeen.Add(vk); return false; }
            _captureSawNonMod = true;
            var mods = _hook.CurrentMods & ~Hotkey.ModOf(vk);
            FinishCapture(new Hotkey { Vk = vk, Mods = mods });
            return true;
        }
        else
        {
            // Модификатор нажали и отпустили без другой клавиши — назначаем сам модификатор (например, правый Ctrl).
            if (Hotkey.IsModifierVk(vk) && !_captureSawNonMod && _captureModsSeen.Contains(vk))
            {
                var mods = _hook.CurrentMods & ~Hotkey.ModOf(vk);
                FinishCapture(new Hotkey { Vk = vk, Mods = mods });
            }
            return false;
        }
    }
}
