namespace Rsx.Portal.Rdp;

/// <summary>
/// Preklad X11 keysym (posiela ich Guacamole.Keyboard v prehliadači) na RDP vstup:
/// ovládacie klávesy ako scancode, bežné znaky ako Unicode (nezávisle od rozloženia klávesnice servera).
/// Pri držanom Ctrl/Alt/Win sa písmená a číslice posielajú ako scancode, aby fungovali skratky (Ctrl+C...).
/// </summary>
public sealed class KeyMapper
{
    public readonly record struct KeyAction(bool Unicode, uint Code, bool Extended);

    private static readonly Dictionary<int, (uint Sc, bool Ext)> Special = new()
    {
        [0xff08] = (0x0E, false), [0xff09] = (0x0F, false), [0xff0d] = (0x1C, false), [0xff1b] = (0x01, false),
        [0xffff] = (0x53, true), [0xff50] = (0x47, true), [0xff51] = (0x4B, true), [0xff52] = (0x48, true),
        [0xff53] = (0x4D, true), [0xff54] = (0x50, true), [0xff55] = (0x49, true), [0xff56] = (0x51, true),
        [0xff57] = (0x4F, true), [0xff63] = (0x52, true), [0xff67] = (0x5D, true), [0xff61] = (0x37, true),
        [0xff14] = (0x46, false), [0xff7f] = (0x45, false), [0xffe5] = (0x3A, false),
        [0xffe1] = (0x2A, false), [0xffe2] = (0x36, false), [0xffe3] = (0x1D, false), [0xffe4] = (0x1D, true),
        [0xffe9] = (0x38, false), [0xffea] = (0x38, true), [0xfe03] = (0x38, true), [0xffe7] = (0x5B, true),
        [0xffeb] = (0x5B, true), [0xffec] = (0x5C, true), [0x20] = (0x39, false),
        [0xff8d] = (0x1C, true), [0xffae] = (0x53, false), [0xffab] = (0x4E, false), [0xffad] = (0x4A, false),
        [0xffaa] = (0x37, false), [0xffaf] = (0x35, true),
        [0xffb0] = (0x52, false), [0xffb1] = (0x4F, false), [0xffb2] = (0x50, false), [0xffb3] = (0x51, false),
        [0xffb4] = (0x4B, false), [0xffb5] = (0x4C, false), [0xffb6] = (0x4D, false), [0xffb7] = (0x47, false),
        [0xffb8] = (0x48, false), [0xffb9] = (0x49, false),
    };

    private static readonly uint[] LetterScancodes =
    {
        0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26, 0x32, // a-m
        0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14, 0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C, // n-z
    };

    private bool _ctrl, _alt, _win;

    static KeyMapper()
    {
        uint[] f = { 0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x44, 0x57, 0x58 };
        for (int i = 0; i < f.Length; i++) Special[0xffbe + i] = (f[i], false);
    }

    public KeyAction? Map(int keysym, bool down)
    {
        switch (keysym)
        {
            case 0xffe3: case 0xffe4: _ctrl = down; break;
            case 0xffe9: case 0xffea: _alt = down; break;
            case 0xffeb: case 0xffec: case 0xffe7: _win = down; break;
        }

        bool shortcut = (_ctrl || _win || _alt) && !(_ctrl && _alt); // Ctrl+Alt = AltGr → znaky ako Unicode
        if (keysym == 0x20 && !shortcut) return new KeyAction(true, 0x20, false);
        if (Special.TryGetValue(keysym, out var s)) return new KeyAction(false, s.Sc, s.Ext);

        uint cp;
        if (keysym >= 0x20 && keysym <= 0xFF) cp = (uint)keysym;
        else if ((keysym & 0xFF000000) == 0x01000000) cp = (uint)(keysym & 0x00FFFFFF);
        else return null;

        if (shortcut)
        {
            char c = char.ToLowerInvariant((char)cp);
            if (c >= 'a' && c <= 'z') return new KeyAction(false, LetterScancodes[c - 'a'], false);
            if (c >= '1' && c <= '9') return new KeyAction(false, (uint)(0x02 + (c - '1')), false);
            if (c == '0') return new KeyAction(false, 0x0B, false);
        }
        return new KeyAction(true, cp, false);
    }

    public IEnumerable<KeyAction> ReleaseAll()
    {
        if (_ctrl) yield return new KeyAction(false, 0x1D, false);
        if (_alt) yield return new KeyAction(false, 0x38, false);
        if (_win) yield return new KeyAction(false, 0x5B, true);
        _ctrl = _alt = _win = false;
    }
}
