using System.Globalization;
using System.Text;
using System.Windows.Media;

namespace NodeDir.Desktop;

// A redirected tool can still emit VT. Each pipe has its own parser and foreground state.
internal sealed class ToolTerminalOutput
{
    private readonly List<Line> _lines = [];
    private object? _invocation;
    private Pipe _stdout = new(), _stderr = new();

    public IReadOnlyList<Line> Lines => _lines;
    public bool NeedsBreak => _lines.Count > 0 && !_lines[^1].Terminated && _lines[^1].Cells.Count > 0;

    // One entry per display column. Null text marks a continuation of a wide glyph or tab.
    internal readonly record struct Cell(string? Text, Color? Foreground);

    internal sealed class Line(int index)
    {
        private static readonly Cell Blank = new(" ", null);
        private bool _edited;

        public int Index { get; } = index;
        public List<Cell> Cells { get; } = [];
        public bool Terminated { get; set; }
        // Preserve the same WPF symbol offsets when replaying a selection after a font change.
        public bool RenderedOpen { get; set; }
        public string GetText() => string.Concat(Cells.Select(cell => cell.Text));

        public void Tab(int column, int next, Color? foreground)
        {
            // A tab moves the cursor; it does not erase any existing glyph on a redraw.
            if (column < Cells.Count) return;
            if (column > Cells.Count) BeginEdit();
            PadTo(column);
            for (var i = column; i < next; i++)
                Cells.Add(new(_edited ? " " : i == column ? "\t" : null, foreground));
        }

        public void Write(int column, Cell cell, int width)
        {
            if (column != Cells.Count) BeginEdit();
            for (var i = column; i < column + width && i < Cells.Count; i++)
                ClearGlyph(i);
            PadTo(column + width);
            Cells[column] = cell;
            if (width == 2) Cells[column + 1] = new(null, cell.Foreground);
        }

        public void Extend(int column, string text, bool grow)
        {
            var glyph = Cells[column];
            if (grow)
            {
                if (column + 1 < Cells.Count)
                {
                    BeginEdit();
                    ClearGlyph(column + 1);
                }
                PadTo(column + 2);
                Cells[column + 1] = new(null, glyph.Foreground);
            }
            Cells[column] = glyph with { Text = text };
        }

        public void Erase(int column, int mode)
        {
            if (Cells.Count == 0 || mode == 0 && column >= Cells.Count) return;
            switch (mode)
            {
                case 0:
                    BeginEdit();
                    ClearGlyph(column);
                    Cells.RemoveRange(column, Cells.Count - column);
                    break;
                case 1:
                    BeginEdit();
                    var last = Math.Min(column, Cells.Count - 1);
                    ClearGlyph(last);
                    for (var i = 0; i <= last; i++) Cells[i] = Blank;
                    break;
                case 2:
                    _edited = true;
                    Cells.Clear();
                    break;
            }
        }

        private void BeginEdit()
        {
            if (_edited) return;
            _edited = true;
            // Ordinary output retains literal tabs for the existing editor layout and copy behavior.
            // Once redrawn, spell out those columns so the surviving text stays in place.
            for (var i = 0; i < Cells.Count; i++)
            {
                if (Cells[i].Text != "\t") continue;
                Cells[i] = Cells[i] with { Text = " " };
                while (i + 1 < Cells.Count && Cells[i + 1].Text is null)
                {
                    i++;
                    Cells[i] = Cells[i] with { Text = " " };
                }
            }
        }

        private void PadTo(int length)
        {
            while (Cells.Count < length) Cells.Add(Blank);
        }

        // Tabs are already expanded. Erasing either half of a wide glyph clears it all.
        private void ClearGlyph(int column)
        {
            if (Cells[column].Text is null) Cells[column - 1] = Blank;
            else if (column + 1 < Cells.Count && Cells[column + 1].Text is null) Cells[column + 1] = Blank;
            Cells[column] = Blank;
        }
    }

    // The invocation is an opaque reference identity, not a file path (paths can repeat).
    // Rows keep their first-seen order even when a different pipe finishes its row first.
    public int? Append(object invocation, string text, bool isError)
    {
        if (!ReferenceEquals(_invocation, invocation))
        {
            _invocation = invocation;
            _stdout = new();
            _stderr = new();
        }
        return (isError ? _stderr : _stdout).Append(text, _lines);
    }

    private sealed class Pipe
    {
        private Line? _line;
        private int _column;
        private int _graphemeStart = -1;
        private char _highSurrogate;
        private static readonly string[] Ascii = Enumerable.Range(0, 128).Select(value => ((char)value).ToString()).ToArray();

        public int? Append(string text, List<Line> lines)
        {
            var previousLine = _line?.Index;
            foreach (var character in text)
            {
                if (_highSurrogate != '\0')
                {
                    var high = _highSurrogate;
                    _highSurrogate = '\0';
                    if (Rune.TryCreate(high, character, out var pair))
                    {
                        Write(pair, GetLine());
                        continue;
                    }
                    Write(Rune.ReplacementChar, GetLine());
                }
                if (character is '\u000d' or '\n' or '\b') _graphemeStart = -1;
                switch (character)
                {
                    case '\r': _column = 0; continue;
                    case '\n':
                        GetLine().Terminated = true;
                        _line = null;
                        _column = 0;
                        continue;
                    case '\b': _column = Math.Max(0, _column - 1); continue;
                }
                if (Consume(character) || (char.IsControl(character) && character != '\t'))
                    continue;
                var line = GetLine();
                if (character == '\t')
                {
                    var next = _column + (8 - _column % 8);
                    line.Tab(_column, next, Foreground);
                    _column = next;
                    _graphemeStart = -1;
                }
                else if (char.IsHighSurrogate(character))
                    _highSurrogate = character;
                else
                    Write(Rune.TryCreate(character, out var rune) ? rune : Rune.ReplacementChar, line);
            }
            return previousLine;

            Line GetLine()
            {
                if (_line is null)
                    lines.Add(_line = new(lines.Count));
                return _line;
            }
        }

        private void Write(Rune rune, Line line)
        {
            var text = rune.IsAscii ? Ascii[rune.Value] : rune.ToString();
            if (_graphemeStart >= 0)
            {
                var previous = line.Cells[_graphemeStart].Text!;
                // Bound repeated concatenation and segmentation of a single combining run.
                // Continue exceptionally long clusters in another cell, never splitting a rune.
                const int maxCellLength = 64;
                if ((!rune.IsAscii || previous[0] >= 128) && previous.Length + text.Length <= maxCellLength)
                {
                    var combined = previous + text;
                    if (StringInfo.GetNextTextElementLength(combined) == combined.Length)
                    {
                        var grow = _column - _graphemeStart == 1 && rune.Value is 0xFE0F or 0x20E3;
                        line.Extend(_graphemeStart, combined, grow);
                        if (grow) _column++;
                        return;
                    }
                }
            }
            var columns = IsWide(rune.Value) ? 2 : 1;
            line.Write(_column, new(text, Foreground), columns);
            _graphemeStart = _column;
            _column += columns;
        }

        // Fixed two-column widths for the common CJK/emoji ranges, independent of WPF font fallback.
        // Ambiguous-width characters are narrow; this is not a font or terminal emulator.
        private static bool IsWide(int value) => value is
            >= 0x1100 and <= 0x115F or 0x2329 or 0x232A or
            >= 0x2E80 and <= 0xA4CF and not 0x303F or >= 0xAC00 and <= 0xD7A3 or
            >= 0xF900 and <= 0xFAFF or >= 0xFE10 and <= 0xFE19 or >= 0xFE30 and <= 0xFE6F or
            >= 0xFF01 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or
            >= 0x1F1E6 and <= 0x1F1FF or >= 0x1F300 and <= 0x1F64F or
            >= 0x1F680 and <= 0x1F6FF or >= 0x1F900 and <= 0x1F9FF or
            >= 0x1F7E0 and <= 0x1F7EB or 0x1F7F0 or >= 0x1FA70 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD;

        private void EditLine(char command, int argument)
        {
            if (command is not ('K' or 'C' or 'D' or 'G')) return;
            _graphemeStart = -1;
            var length = _line?.Cells.Count ?? 0;
            var steps = Math.Clamp(argument, 1, 4096);
            switch (command)
            {
                case 'K': _line?.Erase(_column, argument); break;
                case 'C': _column = (int)Math.Min((long)_column + steps, (long)length + 4096); break;
                case 'D': _column = Math.Max(0, _column - steps); break;
                case 'G': _column = Math.Clamp(argument, 1, Math.Max(4096, length)) - 1; break;
            }
        }

        private enum State { Text, Escape, Csi, String, StringEscape, EscapeIntermediate }
        private State _state;
        private readonly StringBuilder _parameters = new();
        private bool _oversized;
        private Color? Foreground { get; set; }

        // Campbell colors (the standard Windows console palette), in ANSI order.
        private static readonly uint[] Palette =
        [0x0C0C0C, 0xC50F1F, 0x13A10E, 0xC19C00, 0x0037DA, 0x881798, 0x3A96DD, 0xCCCCCC,
         0x767676, 0xE74856, 0x16C60C, 0xF9F1A5, 0x3B78FF, 0xB4009E, 0x61D6D6, 0xF2F2F2];

        private bool Consume(char ch)
        {
            if (ch == '\u001b')
            {
                _state = _state is State.String or State.StringEscape ? State.StringEscape : State.Escape;
                return true;
            }
            switch (_state)
            {
                case State.Text:
                    if (ch != '\u009b') return false;
                    StartCsi();
                    break;
                case State.Escape:
                    if (ch == '[') StartCsi();
                    else _state = ch switch
                    {
                        ']' or 'P' or 'X' or '^' or '_' => State.String,
                        >= ' ' and <= '/' => State.EscapeIntermediate,
                        _ => State.Text
                    };
                    break;
                case State.EscapeIntermediate:
                    if (ch >= '0') _state = State.Text;
                    break;
                case State.Csi:
                    if (ch is >= '@' and <= '~')
                    {
                        if (!_oversized)
                        {
                            var args = _parameters.ToString();
                            if (ch == 'm') SetForeground(args);
                            else if (args.Length == 0 || int.TryParse(args, out _))
                                EditLine(ch, Number(args));
                        }
                        _state = State.Text;
                    }
                    else if (_parameters.Length < 128) _parameters.Append(ch);
                    else _oversized = true;
                    break;
                case State.String:
                    if (ch is '\a' or '\u009c') _state = State.Text;
                    break;
                case State.StringEscape:
                    _state = ch == '\\' ? State.Text : State.String;
                    break;
            }
            return true;
        }

        private void StartCsi()
        {
            _state = State.Csi;
            _parameters.Clear();
            _oversized = false;
        }

        private void SetForeground(string args)
        {
            if (args.Any(ch => ch is not (>= '0' and <= '9' or ';' or ':')))
                return;
            var parameters = args.Split(';');
            for (var i = 0; i < parameters.Length; i++)
            {
                var parts = parameters[i].Split(':');
                switch (Number(parts[0]))
                {
                    case 0 or 39: Foreground = null; break;
                    case >= 30 and <= 37: Foreground = Indexed(Number(parts[0]) - 30); break;
                    case >= 90 and <= 97: Foreground = Indexed(Number(parts[0]) - 90 + 8); break;
                    case 38 or 48 or 58:
                        var foreground = Number(parts[0]) == 38;
                        if (parts.Length > 1)
                        {
                            if (parts is [_, "5", var index]) SetIndex(index, foreground);
                            else if (parts[1] == "2" && parts.Length is 5 or 6)
                                SetRgb(parts[^3], parts[^2], parts[^1], foreground);
                        }
                        else if (++i < parameters.Length)
                        {
                            if (parameters[i] == "5" && i + 1 < parameters.Length)
                                SetIndex(parameters[++i], foreground);
                            else if (parameters[i] == "2" && i + 3 < parameters.Length)
                            {
                                SetRgb(parameters[i + 1], parameters[i + 2], parameters[i + 3], foreground);
                                i += 3;
                            }
                            else return;
                        }
                        break;
                }
            }
        }

        private void SetIndex(string value, bool foreground)
        {
            if (foreground && byte.TryParse(value, out var index))
                Foreground = Indexed(index);
        }

        private void SetRgb(string r, string g, string b, bool foreground)
        {
            if (foreground && byte.TryParse(r, out var red) && byte.TryParse(g, out var green) && byte.TryParse(b, out var blue))
                Foreground = Color.FromRgb(red, green, blue);
        }

        private static int Number(string value) => value.Length == 0 ? 0 : int.TryParse(value, out var number) ? number : -1;

        private static Color Indexed(int index)
        {
            if (index < 16)
            {
                var rgb = Palette[index];
                return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            }
            if (index >= 232)
            {
                var gray = (byte)(8 + (index - 232) * 10);
                return Color.FromRgb(gray, gray, gray);
            }
            index -= 16;
            return Color.FromRgb(Level(index / 36), Level(index / 6 % 6), Level(index % 6));
            static byte Level(int value) => (byte)(value == 0 ? 0 : 55 + value * 40);
        }
    }
}
