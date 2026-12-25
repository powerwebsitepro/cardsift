using System.Text;

namespace Cardsift.Scanning;

/// <summary>A PDF transformation matrix <c>[a b c d e f]</c> (ISO 32000-1, section 8.3.4).</summary>
internal readonly record struct PdfMatrix(double A, double B, double C, double D, double E, double F)
{
    public static readonly PdfMatrix Identity = new(1, 0, 0, 1, 0, 0);

    public static PdfMatrix Translate(double x, double y) => new(1, 0, 0, 1, x, y);

    /// <summary>This matrix, then <paramref name="m"/>.</summary>
    public PdfMatrix Times(PdfMatrix m) => new(
        (A * m.A) + (B * m.C), (A * m.B) + (B * m.D),
        (C * m.A) + (D * m.C), (C * m.B) + (D * m.D),
        (E * m.A) + (F * m.C) + m.E, (E * m.B) + (F * m.D) + m.F);

    public (double X, double Y) Apply(double x, double y) => ((x * A) + (y * C) + E, (x * B) + (y * D) + F);
}

/// <summary>
/// Collects rebuilt text as UTF-8 in the read buffer, and hands it on whenever the buffer fills up.
/// </summary>
internal sealed class PdfTextSink(ArraySegment<byte> buffer, Action<int> flush)
{
    private int _length;

    /// <summary>True when nothing has been written yet, or the last thing written was a space or line break.</summary>
    public bool AtBreak { get; private set; } = true;

    public void Reset()
    {
        _length = 0;
        AtBreak = true;
    }

    public void Write(string text)
    {
        foreach (Rune r in text.EnumerateRunes())
        {
            if (r.Value is '\n' or '\r')
            {
                NewLine();
            }
            else if (Rune.IsWhiteSpace(r))
            {
                Put(' ');
            }
            else if (!Rune.IsControl(r))
            {
                Ensure(4);
                _length += r.EncodeToUtf8(buffer.AsSpan(_length));
                AtBreak = false;
            }
        }
    }

    /// <summary>For a glyph whose text the font doesn't give: U+FFFD, so it still parts the text around it.</summary>
    public void WriteUnknown() => Write("�");

    public void Space()
    {
        if (!AtBreak)
        {
            Put(' ');
        }
    }

    public void NewLine()
    {
        Ensure(1);
        buffer[_length++] = (byte)'\n';
        AtBreak = true;
    }

    /// <summary>Hands on what's collected.</summary>
    public void Flush()
    {
        if (_length > 0)
        {
            flush(_length);
            _length = 0;
        }
    }

    private void Put(char c)
    {
        Ensure(1);
        buffer[_length++] = (byte)c;
        AtBreak = true;
    }

    private void Ensure(int n)
    {
        if (_length + n > buffer.Count)
        {
            Flush();
        }
    }
}

/// <summary>
/// Rebuilds the text of a page from its content stream (section 9.4): the strings shown, decoded with each font, in the
/// order they're drawn. A space goes where the next glyph starts clearly to the right of where the last one ended, and a
/// line break where it starts on another line, so a number drawn one digit at a time (as Chrome does) comes out whole.
/// Text drawn invisibly, such as the OCR layer of a scanned page, is included.
/// </summary>
/// <remarks>
/// <para>The content is read in place: strings are unescaped where they are, so the content passed to <see cref="Run"/> must be a
/// copy that can be changed. Form XObjects the page draws are read too, through <paramref name="decodeForm"/>, which
/// returns the form's decoded content (in locked memory) or an empty span.</para>
/// <para>Only text matters here; paths, images and colours are ignored. Operators are taken as they come, so a damaged
/// stream gives what can be read of it.</para>
/// <para><paramref name="checkpoint"/> is called for each glyph and may throw to stop: a page can hold millions of them,
/// and little or none of their text may reach the sink.</para>
/// </remarks>
internal sealed class PdfTextExtractor(PdfDocument doc, Func<PdfDict, PdfFont> font, PdfTextSink sink,
    Func<PdfStream, int, Memory<byte>> decodeForm, Action? checkpoint = null)
{
    /// <summary>How deep forms may draw other forms.</summary>
    public const int MaxFormDepth = 8;

    /// <summary>How many forms a page may draw, so a page that draws one form many times can't take forever.</summary>
    public const int MaxFormsPerPage = 2000;

    private static readonly Dictionary<int, Op> Operators = BuildOperators();

    private readonly List<Operand> _operands = [];
    private readonly List<Operand> _array = [];
    private int _formsDrawn;

    // Where the last glyph ended, in user space, which way its text ran, and its font size there.
    private bool _hasLast;
    private double _lastX;
    private double _lastY;
    private double _dirX = 1;
    private double _dirY;
    private double _lastSize = 1;

    private enum Op
    {
        SaveState,
        RestoreState,
        Concat,
        BeginText,
        EndText,
        CharSpacing,
        WordSpacing,
        HorizontalScale,
        Leading,
        Font,
        Rise,
        Move,
        MoveSetLeading,
        SetMatrix,
        NextLine,
        Show,
        ShowArray,
        NextLineShow,
        NextLineSpacingShow,
        DrawXObject,
        BeginImage,
    }

    private enum OperandKind
    {
        Number,
        Name,
        String,
        HexString,
        Array,
        Other,
    }

    /// <summary>Starts a new page: what comes next doesn't continue the text before it, and the form count starts over.</summary>
    public void Reset()
    {
        _hasLast = false;
        _formsDrawn = 0;
    }

    /// <summary>
    /// Starts an annotation on the same page: what comes next doesn't continue the text before it, but forms drawn
    /// still count toward the page's <see cref="MaxFormsPerPage"/>.
    /// </summary>
    public void NewPart() => _hasLast = false;

    /// <summary>
    /// Counts a form drawn from outside page content, such as an annotation's appearance, toward the page's
    /// <see cref="MaxFormsPerPage"/>; <see langword="false"/> when the page has drawn its limit.
    /// </summary>
    public bool CountForm()
    {
        if (_formsDrawn >= MaxFormsPerPage)
        {
            return false;
        }

        _formsDrawn++;
        return true;
    }

    /// <summary>Reads a page's (or annotation appearance's) content with its resources.</summary>
    /// <remarks><paramref name="depth"/> is how many forms deep the content already is: 1 for an annotation's appearance.</remarks>
    public void Run(Span<byte> content, PdfDict? resources, PdfMatrix ctm, int depth = 0)
    {
        var state = new GraphicsState { Ctm = ctm };
        Interpret(content, resources, state, depth);
    }

    private void Interpret(Span<byte> content, PdfDict? resources, GraphicsState initial, int depth)
    {
        var stack = new Stack<GraphicsState>();
        GraphicsState gs = initial;
        PdfMatrix tm = PdfMatrix.Identity;
        PdfMatrix tlm = PdfMatrix.Identity;
        var lex = new PdfLexer(content);
        _operands.Clear();
        while (true)
        {
            PdfTokenKind kind = lex.Next();
            switch (kind)
            {
                case PdfTokenKind.End:
                    return;
                case PdfTokenKind.Integer or PdfTokenKind.Real:
                    _operands.Add(new Operand(OperandKind.Number, lex.Number, 0, 0, null));
                    continue;
                case PdfTokenKind.Name:
                    _operands.Add(new Operand(OperandKind.Name, 0, 0, 0, PdfLexer.NameString(lex.Token)));
                    continue;
                case PdfTokenKind.String:
                    _operands.Add(new Operand(OperandKind.String, 0, lex.Start, lex.Length, null));
                    continue;
                case PdfTokenKind.HexString:
                    _operands.Add(new Operand(OperandKind.HexString, 0, lex.Start, lex.Length, null));
                    continue;
                case PdfTokenKind.ArrayStart:
                    ReadArray(ref lex);
                    _operands.Add(new Operand(OperandKind.Array, 0, 0, 0, null));
                    continue;
                case PdfTokenKind.DictStart:
                    SkipDict(ref lex);
                    _operands.Add(new Operand(OperandKind.Other, 0, 0, 0, null));
                    continue;
                case PdfTokenKind.Keyword:
                    break;
                default:
                    continue;
            }

            if (!TryOperator(lex.Token, out Op op))
            {
                _operands.Clear();
                continue;
            }

            switch (op)
            {
                case Op.SaveState:
                    if (stack.Count < 256)
                    {
                        stack.Push(gs.Clone());
                    }

                    break;
                case Op.RestoreState:
                    if (stack.Count > 0)
                    {
                        gs = stack.Pop();
                    }

                    break;
                case Op.Concat when Matrix(0) is { } m:
                    gs.Ctm = m.Times(gs.Ctm);
                    break;
                case Op.BeginText:
                    tm = tlm = PdfMatrix.Identity;
                    break;
                case Op.CharSpacing when Number(0, 1) is { } v:
                    gs.CharSpacing = v;
                    break;
                case Op.WordSpacing when Number(0, 1) is { } v:
                    gs.WordSpacing = v;
                    break;
                case Op.HorizontalScale when Number(0, 1) is { } v:
                    gs.HorizontalScale = v / 100;
                    break;
                case Op.Leading when Number(0, 1) is { } v:
                    gs.Leading = v;
                    break;
                case Op.Rise when Number(0, 1) is { } v:
                    gs.Rise = v;
                    break;
                case Op.Font when _operands.Count >= 2 && _operands[^2].Name is { } name && Number(1, 2) is { } size:
                    gs.FontSize = size;
                    gs.Font = doc.Dict(doc.Dict(resources?["Font"])?[name]) is { } f ? font(f) : PdfFont.Fallback;
                    break;
                case Op.Move when Number(0, 2) is { } x && Number(1, 2) is { } y:
                    tm = tlm = PdfMatrix.Translate(x, y).Times(tlm);
                    break;
                case Op.MoveSetLeading when Number(0, 2) is { } x && Number(1, 2) is { } y:
                    gs.Leading = -y;
                    tm = tlm = PdfMatrix.Translate(x, y).Times(tlm);
                    break;
                case Op.SetMatrix when Matrix(0) is { } m:
                    tm = tlm = m;
                    break;
                case Op.NextLine:
                    tm = tlm = PdfMatrix.Translate(0, -gs.Leading).Times(tlm);
                    break;
                case Op.Show when Last(OperandKind.String, OperandKind.HexString) is { } s:
                    Show(content, s, gs, ref tm);
                    break;
                case Op.ShowArray when _operands.Count > 0 && _operands[^1].Kind == OperandKind.Array:
                    foreach (Operand item in _array)
                    {
                        if (item.Kind == OperandKind.Number)
                        {
                            tm = PdfMatrix.Translate(-item.Number / 1000 * gs.FontSize * gs.HorizontalScale, 0).Times(tm);
                        }
                        else
                        {
                            Show(content, item, gs, ref tm);
                        }
                    }

                    break;
                case Op.NextLineShow when Last(OperandKind.String, OperandKind.HexString) is { } s:
                    tm = tlm = PdfMatrix.Translate(0, -gs.Leading).Times(tlm);
                    Show(content, s, gs, ref tm);
                    break;
                case Op.NextLineSpacingShow when _operands.Count >= 3 && Last(OperandKind.String, OperandKind.HexString) is { } s:
                    gs.WordSpacing = _operands[^3].Number;
                    gs.CharSpacing = _operands[^2].Number;
                    tm = tlm = PdfMatrix.Translate(0, -gs.Leading).Times(tlm);
                    Show(content, s, gs, ref tm);
                    break;
                case Op.DrawXObject when _operands.Count > 0 && _operands[^1].Name is { } name:
                    DrawForm(name, resources, gs, depth);
                    break;
                case Op.BeginImage:
                    SkipInlineImage(ref lex);
                    break;
                default:
                    break;
            }

            _operands.Clear();
        }
    }

    private void DrawForm(string name, PdfDict? resources, GraphicsState gs, int depth)
    {
        if (depth >= MaxFormDepth || _formsDrawn >= MaxFormsPerPage
            || doc.Resolve(doc.Dict(resources?["XObject"])?[name]) is not PdfStream form || doc.NameOf(form.Dict["Subtype"]) != "Form")
        {
            return;
        }

        _formsDrawn++;
        Memory<byte> content = decodeForm(form, depth + 1);
        if (content.IsEmpty)
        {
            return;
        }

        GraphicsState inner = gs.Clone();
        if (doc.Resolve(form.Dict["Matrix"]) is PdfArray { Items.Count: 6 } m && ToMatrix(m) is { } matrix)
        {
            inner.Ctm = matrix.Times(inner.Ctm);
        }

        // The operand lists are shared: the caller clears them after this operator anyway.
        Interpret(content.Span, doc.Dict(form.Dict["Resources"]) ?? resources, inner, depth + 1);
    }

    /// <summary>Shows a string: each glyph's text, with a space or line break first where its position calls for one.</summary>
    private void Show(Span<byte> content, Operand s, GraphicsState gs, ref PdfMatrix tm)
    {
        Span<byte> raw = content.Slice(s.Start, s.Length);
        int length = s.Kind == OperandKind.HexString ? PdfLexer.DecodeHex(raw) : PdfLexer.UnescapeLiteral(raw);
        ReadOnlySpan<byte> bytes = raw[..length];
        PdfFont f = gs.Font;
        for (int i = 0; i < bytes.Length;)
        {
            checkpoint?.Invoke();
            int n = f.NextCode(bytes, i, out uint code);
            i += n;
            PdfMatrix trm = tm.Times(gs.Ctm);
            (double x, double y) = trm.Apply(0, gs.Rise);
            Separate(x, y);

            if (f.Text(code) is { } text)
            {
                sink.Write(text);
            }
            else
            {
                sink.WriteUnknown();
            }

            double advance = ((f.Width(code) * f.Scale * gs.FontSize) + gs.CharSpacing + (n == 1 && code == 32 ? gs.WordSpacing : 0))
                * gs.HorizontalScale;
            tm = PdfMatrix.Translate(advance, 0).Times(tm);

            PdfMatrix end = tm.Times(gs.Ctm);
            (_lastX, _lastY) = end.Apply(0, gs.Rise);
            double dir = Math.Sqrt((end.A * end.A) + (end.B * end.B));
            (_dirX, _dirY) = dir > 1e-9 ? (end.A / dir, end.B / dir) : (1, 0);
            double size = Math.Abs(gs.FontSize) * Math.Sqrt((end.C * end.C) + (end.D * end.D));
            _lastSize = size > 1e-6 && double.IsFinite(size) ? size : 1;
            _hasLast = true;
        }

        CryptographicClear(raw);
    }

    /// <summary>
    /// A line break when the glyph at (<paramref name="x"/>, <paramref name="y"/>) is off the last glyph's line by more
    /// than half the font size; a space when it starts more than a fifth of the font size to the right of where the last
    /// one ended, or well to its left.
    /// </summary>
    private void Separate(double x, double y)
    {
        if (!_hasLast)
        {
            return;
        }

        double dx = x - _lastX;
        double dy = y - _lastY;
        double along = (dx * _dirX) + (dy * _dirY);
        double across = (dy * _dirX) - (dx * _dirY);
        if (!double.IsFinite(along) || !double.IsFinite(across) || Math.Abs(across) > 0.5 * _lastSize)
        {
            if (!sink.AtBreak)
            {
                sink.NewLine();
            }
        }
        else if (along > 0.2 * _lastSize || along < -_lastSize)
        {
            sink.Space();
        }
    }

    // The decoded string has been written to the sink; clear it where it sits in the content copy.
    private static void CryptographicClear(Span<byte> raw) => System.Security.Cryptography.CryptographicOperations.ZeroMemory(raw);

    private void ReadArray(ref PdfLexer lex)
    {
        _array.Clear();
        int depth = 0;
        while (true)
        {
            switch (lex.Next())
            {
                case PdfTokenKind.End:
                    return;
                case PdfTokenKind.ArrayEnd when depth == 0:
                    return;
                case PdfTokenKind.ArrayEnd:
                    depth--;
                    break;
                case PdfTokenKind.ArrayStart:
                    depth++;
                    break;
                case PdfTokenKind.Integer or PdfTokenKind.Real when depth == 0:
                    _array.Add(new Operand(OperandKind.Number, lex.Number, 0, 0, null));
                    break;
                case PdfTokenKind.String when depth == 0:
                    _array.Add(new Operand(OperandKind.String, 0, lex.Start, lex.Length, null));
                    break;
                case PdfTokenKind.HexString when depth == 0:
                    _array.Add(new Operand(OperandKind.HexString, 0, lex.Start, lex.Length, null));
                    break;
                default:
                    break;
            }
        }
    }

    private static void SkipDict(ref PdfLexer lex)
    {
        int depth = 1;
        while (depth > 0)
        {
            switch (lex.Next())
            {
                case PdfTokenKind.End:
                    return;
                case PdfTokenKind.DictStart:
                    depth++;
                    break;
                case PdfTokenKind.DictEnd:
                    depth--;
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Skips <c>BI ... ID</c> binary data <c>EI</c> (section 8.9.7): the data isn't tokens.</summary>
    private static void SkipInlineImage(ref PdfLexer lex)
    {
        while (lex.Next() != PdfTokenKind.End)
        {
            if (lex.Is("ID"u8))
            {
                break;
            }
        }

        ReadOnlySpan<byte> d = lex.Data;
        int p = Math.Min(lex.Position + 1, d.Length); // one white-space byte after ID
        while (p + 1 < d.Length)
        {
            int i = d[p..].IndexOf("EI"u8);
            if (i < 0)
            {
                break;
            }

            p += i;
            bool before = p > 0 && PdfLexer.IsWhite(d[p - 1]);
            bool after = p + 2 >= d.Length || PdfLexer.IsWhite(d[p + 2]);
            if (before && after)
            {
                lex.Position = p + 2;
                return;
            }

            p += 2;
        }

        lex.Position = d.Length;
    }

    // The operator's own operands are the last <paramref name="arity"/> ones; any extra before them are ignored.
    private double? Number(int index, int arity)
    {
        if (_operands.Count < arity)
        {
            return null;
        }

        Operand o = _operands[_operands.Count - arity + index];
        return o.Kind == OperandKind.Number && double.IsFinite(o.Number) ? o.Number : null;
    }

    private PdfMatrix? Matrix(int start)
    {
        if (_operands.Count < start + 6)
        {
            return null;
        }

        int o = _operands.Count - 6;
        Span<double> v = stackalloc double[6];
        for (int i = 0; i < 6; i++)
        {
            if (_operands[o + i].Kind != OperandKind.Number || !double.IsFinite(_operands[o + i].Number))
            {
                return null;
            }

            v[i] = _operands[o + i].Number;
        }

        return new PdfMatrix(v[0], v[1], v[2], v[3], v[4], v[5]);
    }

    private PdfMatrix? ToMatrix(PdfArray a)
    {
        Span<double> v = stackalloc double[6];
        for (int i = 0; i < 6; i++)
        {
            if (doc.NumberOf(a.Items[i]) is not double d || !double.IsFinite(d))
            {
                return null;
            }

            v[i] = d;
        }

        return new PdfMatrix(v[0], v[1], v[2], v[3], v[4], v[5]);
    }

    private Operand? Last(OperandKind a, OperandKind b) =>
        _operands.Count > 0 && (_operands[^1].Kind == a || _operands[^1].Kind == b) ? _operands[^1] : null;

    private static bool TryOperator(ReadOnlySpan<byte> word, out Op op)
    {
        op = default;
        return word.Length <= 3 && Operators.TryGetValue(Key(word), out op);
    }

    private static int Key(ReadOnlySpan<byte> word)
    {
        int k = 0;
        for (int i = 0; i < word.Length; i++)
        {
            k |= word[i] << (8 * i);
        }

        return k;
    }

    private static Dictionary<int, Op> BuildOperators()
    {
        (string Word, Op Op)[] list =
        [
            ("q", Op.SaveState), ("Q", Op.RestoreState), ("cm", Op.Concat), ("BT", Op.BeginText), ("ET", Op.EndText),
            ("Tc", Op.CharSpacing), ("Tw", Op.WordSpacing), ("Tz", Op.HorizontalScale), ("TL", Op.Leading),
            ("Tf", Op.Font), ("Ts", Op.Rise), ("Td", Op.Move), ("TD", Op.MoveSetLeading), ("Tm", Op.SetMatrix),
            ("T*", Op.NextLine), ("Tj", Op.Show), ("TJ", Op.ShowArray), ("'", Op.NextLineShow),
            ("\"", Op.NextLineSpacingShow), ("Do", Op.DrawXObject), ("BI", Op.BeginImage),
        ];
        var map = new Dictionary<int, Op>();
        foreach ((string word, Op op) in list)
        {
            map[Key(Encoding.ASCII.GetBytes(word))] = op;
        }

        return map;
    }

    private readonly record struct Operand(OperandKind Kind, double Number, int Start, int Length, string? Name);

    private sealed class GraphicsState
    {
        public PdfMatrix Ctm { get; set; } = PdfMatrix.Identity;

        public PdfFont Font { get; set; } = PdfFont.Fallback;

        public double FontSize { get; set; } = 1;

        public double CharSpacing { get; set; }

        public double WordSpacing { get; set; }

        public double HorizontalScale { get; set; } = 1;

        public double Leading { get; set; }

        public double Rise { get; set; }

        public GraphicsState Clone() => (GraphicsState)MemberwiseClone();
    }
}
