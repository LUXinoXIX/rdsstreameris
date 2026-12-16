using System.Globalization;
using System.Text;

namespace Rsx.Portal.Guac;

/// <summary>
/// Jedna inštrukcia Guacamole protokolu: "LEN.OPCODE,LEN.ARG,...;".
/// Dĺžky sú v Unicode kódových bodoch (nie v UTF-16 jednotkách ani bajtoch).
/// </summary>
public sealed record GuacInstruction(string Opcode, IReadOnlyList<string> Args)
{
    public GuacInstruction(string opcode, params string[] args) : this(opcode, (IReadOnlyList<string>)args) { }

    public override string ToString()
    {
        var sb = new StringBuilder();
        AppendElement(sb, Opcode);
        foreach (var a in Args)
        {
            sb.Append(',');
            AppendElement(sb, a);
        }
        sb.Append(';');
        return sb.ToString();
    }

    private static void AppendElement(StringBuilder sb, string value)
    {
        sb.Append(CodePointLength(value).ToString(CultureInfo.InvariantCulture));
        sb.Append('.');
        sb.Append(value);
    }

    public static int CodePointLength(string s)
    {
        int n = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            n++;
        }
        return n;
    }
}

/// <summary>
/// Prúdový parser: prijíma text po kúskoch a vracia celé inštrukcie
/// (aj ich surový text, aby sa dali preposlať bez zmeny).
/// </summary>
public sealed class GuacParser
{
    private readonly StringBuilder _buffer = new();
    private const int MaxBuffer = 8 * 1024 * 1024;

    public void Append(string text)
    {
        _buffer.Append(text);
        if (_buffer.Length > MaxBuffer) throw new InvalidDataException("Guacamole inštrukcia je príliš dlhá.");
    }

    /// <summary>Vyberie z bufferu všetky celé inštrukcie.</summary>
    public IEnumerable<(GuacInstruction Instruction, string Raw)> Drain()
    {
        var result = new List<(GuacInstruction, string)>();
        string data = _buffer.ToString();
        int pos = 0;
        while (TryParse(data, pos, out var instr, out int end))
        {
            result.Add((instr!, data.Substring(pos, end - pos)));
            pos = end;
        }
        if (pos > 0) _buffer.Remove(0, pos);
        return result;
    }

    /// <summary>Vráti text všetkých celých inštrukcií naraz (rýchla cesta pre preposielanie).</summary>
    public string? DrainRaw()
    {
        string data = _buffer.ToString();
        int pos = 0;
        while (TryParse(data, pos, out _, out int end)) pos = end;
        if (pos == 0) return null;
        _buffer.Remove(0, pos);
        return data.Substring(0, pos);
    }

    internal static bool TryParse(string data, int start, out GuacInstruction? instruction, out int end)
    {
        instruction = null;
        end = start;
        var elements = new List<string>();
        int i = start;
        while (true)
        {
            // dĺžka
            int lenStart = i;
            while (i < data.Length && data[i] >= '0' && data[i] <= '9') i++;
            if (i >= data.Length) return false;
            if (data[i] != '.' || i == lenStart) throw new InvalidDataException("Neplatná Guacamole inštrukcia.");
            int len = int.Parse(data.AsSpan(lenStart, i - lenStart), CultureInfo.InvariantCulture);
            i++; // '.'
            int valueStart = i;
            int cps = 0;
            while (cps < len)
            {
                if (i >= data.Length) return false;
                if (char.IsHighSurrogate(data[i]))
                {
                    if (i + 1 >= data.Length) return false;
                    i += 2;
                }
                else i++;
                cps++;
            }
            if (i >= data.Length) return false;
            elements.Add(data.Substring(valueStart, i - valueStart));
            char term = data[i++];
            if (term == ';') break;
            if (term != ',') throw new InvalidDataException("Neplatný oddeľovač v Guacamole inštrukcii.");
        }
        instruction = new GuacInstruction(elements[0], elements.Skip(1).ToArray());
        end = i;
        return true;
    }
}
