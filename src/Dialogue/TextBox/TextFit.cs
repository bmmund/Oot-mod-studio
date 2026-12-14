using System.Globalization;
using System.Text;

namespace OotModStudio.Dialogue.TextBox;

/// Whether a line of dialogue fits the game's talk window, and how to break it so that it does.
///
/// The game does not wrap text: it draws the line breaks that are written and nothing else, so a line that is
/// too long runs out of the window on both sides (seen in the game). Width is measured with the game's own font
/// (the same advances the preview draws with) against the width of the window's text pane; how many lines a
/// page may have is taken from the game's own dialogue (no page of the game has more).
public sealed class TextFit
{
    /// Width of the text pane, the font's em height at {size:100}, and the extra space after each character,
    /// all in the layout's units.
    public float BoxWidth { get; }
    public float FontSize { get; }
    public float CharSpace { get; }
    /// The most lines one page of the game's dialogue has (at any text size).
    public int MaxLines { get; }

    readonly Func<char, float> _advance;      // of a character, in ems
    readonly Func<char, bool>? _known;        // the game font that was loaded has the character

    /// <paramref name="advanceEm"/>: how far a character moves the pen, in ems.
    /// <paramref name="known"/>: whether the measure is the game's own for a character (null: for all).
    public TextFit(Func<char, float> advanceEm, float fontSize, float charSpace, float boxWidth, int maxLines = DefaultMaxLines, Func<char, bool>? known = null)
    {
        _known = known;
        _advance = advanceEm; FontSize = fontSize; CharSpace = charSpace; BoxWidth = boxWidth; MaxLines = Math.Max(1, maxLines);
    }

    /// The most lines a page has anywhere in the game's talk-window dialogue (EventFlowMsg, the language the tests read; checked
    /// by the tests): 3, for normal text and for the smaller {size:80} text alike.
    public const int DefaultMaxLines = 3;

    /// The measure of the game's talk window.
    public static TextFit For(TextBoxAssets a)
    {
        var box = TextBoxMetrics.MessageArea(a);
        return new TextFit(c => a.Glyph(c) is { } g ? g.Glyph.Advance / g.Font.UnitsPerEm : TextBoxMetrics.FallbackAdvance(c), box.FontSize, box.CharSpace, box.Width,
            known: c => char.IsWhiteSpace(c) || char.IsControl(c) || a.Glyph(c) != null);
    }

    /// False when the text has characters the loaded game font lacks: their width here is a stand-in's, so whether
    /// the line fits is not known (the game draws some languages with other font files, which are not loaded).
    public bool CanMeasure(string? markup)
    {
        if (_known == null) return true;
        foreach (var page in TextRuns.Parse(markup))
            foreach (char c in page.PlainText) if (!_known(c)) return false;
        return true;
    }

    float Advance(char c, int size) => _advance(c) * FontSize * size / 100f + CharSpace * size / 100f;

    // ------------------------------------------------------------------ measuring

    /// One written line: which page and line (from 0), its width in layout units and as a share of the box (1 = exactly full).
    public readonly record struct Line(int Page, int Index, float Width, float Share, string Text);

    /// Every line of the markup as the game would draw it.
    public List<Line> Measure(string? markup)
    {
        var res = new List<Line>();
        var pages = TextRuns.Parse(markup);
        for (int p = 0; p < pages.Count; p++)
        {
            float w = 0; int line = 0, last = 100;
            var text = new StringBuilder();
            void End()
            {
                float width = text.Length > 0 ? w - CharSpace * last / 100f : 0;
                res.Add(new Line(p, line++, width, width / BoxWidth, text.ToString()));
                w = 0; text.Clear();
            }
            foreach (var r in pages[p].Runs)
                foreach (char c in r.Text)
                {
                    if (c == '\n') { End(); continue; }
                    w += Advance(c, r.Size); last = r.Size;
                    text.Append(c);
                }
            End();
        }
        return res;
    }

    /// What does not fit, in plain words; empty when everything does.
    public List<string> Problems(string? markup)
    {
        var res = new List<string>();
        var lines = Measure(markup);
        int pages = lines.Count == 0 ? 0 : lines[^1].Page + 1;
        foreach (var l in lines)
            if (l.Share > 1.0005f)
                res.Add($"{(pages > 1 ? $"Page {l.Page + 1}, line" : "Line")} {l.Index + 1} is {Math.Max(1, (int)MathF.Round((l.Share - 1) * 100))}% too wide for the text box");
        foreach (var g in lines.GroupBy(l => l.Page))
            if (g.Count() > MaxLines)
                res.Add($"{(pages > 1 ? $"Page {g.Key + 1}" : "This page")} has {g.Count()} lines; the box shows {MaxLines}");
        return res;
    }

    public bool Fits(string? markup) => Problems(markup).Count == 0;

    // ------------------------------------------------------------------ fitting

    sealed class Word
    {
        public StringBuilder Raw = new();
        public float Width;
        public float SpaceBefore;       // the width of the space that joins it to the word before
        public int SizeAfter = 100, ColorAfter = -1;
    }

    /// The markup with its text broken again at word boundaries so that every line fits the box: lines of a page
    /// come out about equally long (the way the game's own two-line pages are written), a page that would need
    /// more lines than the box shows goes on on a new {page}, tags stay whole and where they were, and a colour or
    /// size that is open at a new page break is opened again after it. Pages that already fit are left exactly as
    /// they are. A single word wider than the box stays on a line of its own (still too wide).
    public string Fit(string markup)
    {
        string s = markup.Replace("\r\n", "\n").Replace('\r', '\n');
        // split into pages where the preview and the writer see one (kept as written)
        var sb = new StringBuilder(s.Length + 16);
        foreach (var (text, brk) in MarkupTokens.Pages(s))
        {
            sb.Append(PageFits(text) ? text : FitPage(text));
            sb.Append(brk);
        }
        return sb.ToString();
    }

    bool PageFits(string page)
    {
        var lines = Measure(page);
        return lines.Count <= MaxLines && lines.All(l => l.Share <= 1.0005f);
    }

    string FitPage(string page)
    {
        // words (with the tags that touch them) and the spaces between; written line breaks count as spaces
        var words = new List<Word>();
        Word? cur = null;
        int size = 100, color = -1;
        float space = 0;
        bool gap = false;
        Word Current()
        {
            if (cur == null) { cur = new Word { SpaceBefore = words.Count > 0 ? Math.Max(space, Advance(' ', size)) : 0 }; words.Add(cur); space = 0; gap = false; }
            return cur;
        }
        var tokens = MarkupTokens.Read(page);
        for (int k = 0; k < tokens.Count; k++)
        {
            var t = tokens[k];
            if (t.Kind == MarkupPiece.Tag)
            {
                switch (t.Head)
                {
                    case "size" when t.TryNumber(out int sz): size = Math.Clamp(sz, 10, 400); break;
                    case "color" when t.TryNumber(out int col): color = col == 0xFFFF ? -1 : col; break;
                    case "/color" when t.Arg.Length == 0: color = -1; break;
                }
                // a tag after a space belongs to the word that follows; one that ends the text stays with the last word
                var w = gap || cur == null ? (HasWordAhead(tokens, k + 1) || words.Count == 0 ? StartWord() : words[^1]) : cur;
                w.Raw.Append(page, t.Start, t.Length);
            }
            else if (t.Kind != MarkupPiece.Text)
            {
                // a doubled brace (one brace wide), or a brace no tag closes: written as it stands
                var w = Current(); w.Raw.Append(page, t.Start, t.Length); w.Width += Advance(t.Text.Length > 0 ? t.Text[0] : '{', size);
            }
            else
                foreach (char c in t.Text)
                {
                    if (c is ' ' or '\n' or '　')
                    {
                        if (cur != null) { cur.SizeAfter = size; cur.ColorAfter = color; }
                        cur = null; gap = true;
                        if (c != '\n') space += Advance(c, size);
                    }
                    else { var w = Current(); w.Raw.Append(c); w.Width += Advance(c, size); }
                    if (cur != null) { cur.SizeAfter = size; cur.ColorAfter = color; }
                }
            if (cur != null) { cur.SizeAfter = size; cur.ColorAfter = color; }
        }
        if (words.Count == 0) return page;

        Word StartWord() { cur = null; return Current(); }

        // how many lines it takes when each is filled as far as it goes
        var greedy = new List<int> { 0 };                 // index of the first word of each line
        float width = 0;
        for (int i = 0; i < words.Count; i++)
        {
            float add = (i == greedy[^1] ? 0 : words[i].SpaceBefore) + words[i].Width;
            if (i > greedy[^1] && width + add > BoxWidth) { greedy.Add(i); width = words[i].Width; }
            else width += add;
        }
        // as many pages as that needs, each with the lines balanced
        int total = greedy.Count, pages = (total + MaxLines - 1) / MaxLines;
        var sb = new StringBuilder(page.Length + 16);
        int first = 0;
        for (int p = 0; p < pages; p++)
        {
            int lineFrom = p * total / pages, lineTo = (p + 1) * total / pages;          // lines of this page, evenly shared out
            int last = lineTo < total ? greedy[lineTo] : words.Count;
            var starts = Balance(words, first, last, lineTo - lineFrom);
            for (int k = 0; k < starts.Count; k++)
            {
                int to = k + 1 < starts.Count ? starts[k + 1] : last;
                if (k > 0) sb.Append('\n');
                for (int i = starts[k]; i < to; i++) { if (i > starts[k]) sb.Append(' '); sb.Append(words[i].Raw); }
            }
            if (last < words.Count)
            {
                sb.Append("{page}");
                var before = words[last - 1];
                if (before.SizeAfter != 100) sb.Append("{size:").Append(before.SizeAfter.ToString(CultureInfo.InvariantCulture)).Append('}');
                if (before.ColorAfter >= 0) sb.Append("{color:").Append(before.ColorAfter.ToString(CultureInfo.InvariantCulture)).Append('}');
            }
            first = last;
        }
        return sb.ToString();
    }

    static bool HasWordAhead(List<MarkupToken> tokens, int from)
    {
        for (int k = from; k < tokens.Count; k++)
        {
            var t = tokens[k];
            if (t.Kind == MarkupPiece.Tag) continue;
            if (t.Kind != MarkupPiece.Text) return true;
            foreach (char c in t.Text) if (c is not (' ' or '\n' or '　')) return true;
        }
        return false;
    }

    /// Breaks words[from..to) into at most <paramref name="lines"/> lines so that the widest line is as narrow as
    /// it can be (and, among those, the earlier lines are the longer ones). Returns the first word of each line.
    List<int> Balance(List<Word> words, int from, int to, int lines)
    {
        int n = to - from;
        lines = Math.Clamp(lines, 1, Math.Max(1, n));
        float W(int a, int b)            // width of words a..b-1 on one line
        {
            float w = 0;
            for (int i = a; i < b; i++) w += (i == a ? 0 : words[i].SpaceBefore) + words[i].Width;
            return w;
        }
        // best[k][i]: the smallest possible widest line when words from+i.. are set in k lines
        var best = new float[lines + 1, n + 1];
        var cut = new int[lines + 1, n + 1];
        for (int i = 0; i <= n; i++) best[1, i] = W(from + i, to);
        for (int k = 2; k <= lines; k++)
            for (int i = 0; i <= n; i++)
            {
                best[k, i] = float.MaxValue;
                for (int j = i + 1; j <= n - (k - 1); j++)
                {
                    float m = Math.Max(W(from + i, from + j), best[k - 1, j]);
                    if (m <= best[k, i] + 0.01f) { best[k, i] = m; cut[k, i] = j; }       // "<=": later cuts win, so earlier lines are longer
                }
                if (best[k, i] == float.MaxValue) { best[k, i] = best[k - 1, i]; cut[k, i] = -1; }
            }
        var starts = new List<int> { from };
        int at = 0;
        for (int k = lines; k >= 2; k--)
        {
            int j = cut[k, at];
            if (j < 0) continue;
            starts.Add(from + j);
            at = j;
        }
        return starts;
    }
}
