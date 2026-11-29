using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace FormOCR.Core;

public static class FormLineParser
{
    // Turns OCR lines into fields.
    //
    // When every line has a box (the OCR service sends them), a label such as "Operator:" is paired with
    // the text on the SAME ROW to its right, so a skipped or out-of-order line can no longer shift every
    // later value onto the wrong field. If a label has nothing on its row, the closest text directly under
    // it is used. If there is nothing there either, the field is left empty with confidence 0, so the
    // review screen flags it instead of silently taking another field's value.
    //
    // Without boxes it falls back to the original rule: a label with nothing after the colon takes the
    // next line. Pages are handled separately, so a value never crosses a page break.
    public static List<FormField> Parse(IEnumerable<OcrRegion> regions)
    {
        var fields = new List<FormField>();
        int other = 0;

        foreach (var page in regions.Where(r => !string.IsNullOrWhiteSpace(r.Text))
                                    .GroupBy(r => r.Page)
                                    .OrderBy(g => g.Key))
        {
            var lines = page.ToList();
            if (lines.All(HasBox)) ParseByLayout(lines, fields, ref other);
            else ParseByOrder(lines, fields, ref other);
        }

        return fields;
    }

    private static bool HasBox(OcrRegion r) =>
        r.Box is { Length: 4 } b && b[2] > b[0] && b[3] > b[1];

    private static double Overlap(double a1, double a2, double b1, double b2) =>
        Math.Max(0, Math.Min(a2, b2) - Math.Max(a1, b1));

    // "Label: value" -> true. Times such as 10:30 and very long prefixes are not labels.
    private static bool TrySplitLabel(string text, out string label, out string value)
    {
        label = "";
        value = "";

        int c = text.IndexOf(':');
        bool isTime = c > 0 && c < text.Length - 1 && char.IsDigit(text[c - 1]) && char.IsDigit(text[c + 1]);
        if (c <= 0 || c > 60 || isTime) return false;

        label = text[..c].Trim();
        value = text[(c + 1)..].Trim();
        return true;
    }

    private static void ParseByLayout(List<OcrRegion> lines, List<FormField> fields, ref int other)
    {
        int n = lines.Count;
        var text = new string[n];
        var name = new string[n];
        var inline = new string[n];
        var isLabel = new bool[n];

        for (int i = 0; i < n; i++)
        {
            text[i] = lines[i].Text.Trim();
            isLabel[i] = TrySplitLabel(text[i], out name[i], out inline[i]);
        }

        var attached = new List<int>[n];   // lines that became each label's value
        var taken = new bool[n];           // lines already used as a value
        var open = Enumerable.Range(0, n).Where(i => isLabel[i] && inline[i].Length == 0).ToList();

        // 1) Same row, to the right of a label. If several labels fit, the nearest one on its left wins.
        for (int j = 0; j < n; j++)
        {
            if (isLabel[j]) continue;

            var v = lines[j].Box!;
            int best = -1;
            double bestGap = double.MaxValue;

            foreach (int i in open)
            {
                var l = lines[i].Box!;
                double smaller = Math.Min(l[3] - l[1], v[3] - v[1]);
                if (Overlap(l[1], l[3], v[1], v[3]) < 0.3 * smaller) continue;   // not on the same row

                double gap = v[0] - l[2];
                if (gap < -0.5 * (l[3] - l[1])) continue;                         // starts before the label ends
                if (gap < bestGap) { bestGap = gap; best = i; }
            }

            if (best >= 0)
            {
                (attached[best] ??= new List<int>()).Add(j);
                taken[j] = true;
            }
        }

        // 2) Nothing on the row: take the closest unused line directly under the label.
        foreach (int i in open)
        {
            if (attached[i] is { Count: > 0 }) continue;

            var l = lines[i].Box!;
            double h = l[3] - l[1];
            int best = -1;
            double bestDrop = double.MaxValue;

            for (int j = 0; j < n; j++)
            {
                if (isLabel[j] || taken[j]) continue;

                var v = lines[j].Box!;
                double drop = v[1] - l[3];
                if (drop < -0.5 * h || drop > 1.5 * h) continue;
                if (v[0] > l[2] || v[2] < l[0]) continue;                         // must sit under the label
                if (drop < bestDrop) { bestDrop = drop; best = j; }
            }

            if (best >= 0)
            {
                attached[i] = new List<int> { best };
                taken[best] = true;
            }
        }

        // 3) Build the fields in the order the OCR returned the lines.
        for (int i = 0; i < n; i++)
        {
            var r = lines[i];

            if (isLabel[i])
            {
                string value = inline[i];
                double confidence = r.Confidence;

                if (value.Length == 0 && attached[i] is { Count: > 0 } parts)
                {
                    var ordered = parts.OrderBy(j => lines[j].Box![0]).ToList();
                    value = string.Join(" ", ordered.Select(j => text[j]));
                    confidence = Math.Min(confidence, ordered.Min(j => lines[j].Confidence));
                }

                fields.Add(new FormField
                {
                    Name = name[i], Value = value, Page = r.Page,
                    Confidence = value.Length == 0 ? 0 : confidence   // empty = needs review
                });
            }
            else if (!taken[i])
            {
                fields.Add(new FormField
                {
                    Name = $"Text {++other}", Value = text[i], Confidence = r.Confidence,
                    Page = r.Page, Labeled = false
                });
            }
        }
    }

    // Original behaviour, used when the lines have no positions.
    private static void ParseByOrder(List<OcrRegion> lines, List<FormField> fields, ref int other)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var r = lines[i];
            var text = r.Text.Trim();

            if (TrySplitLabel(text, out var name, out var value))
            {
                double confidence = r.Confidence;

                if (value.Length == 0 && i + 1 < lines.Count && !lines[i + 1].Text.Contains(':'))
                {
                    var next = lines[++i];
                    value = next.Text.Trim();
                    confidence = Math.Min(confidence, next.Confidence);
                }

                fields.Add(new FormField
                {
                    Name = name, Value = value, Page = r.Page,
                    Confidence = value.Length == 0 ? 0 : confidence
                });
            }
            else
            {
                fields.Add(new FormField
                {
                    Name = $"Text {++other}", Value = text, Confidence = r.Confidence,
                    Page = r.Page, Labeled = false
                });
            }
        }
    }
}

public static class CsvFieldParser
{
    // Two kinds of CSV are supported:
    //   * 3 or more columns: a table with a header row. Every cell becomes a field named
    //     "<column> (row N)", so nothing in the file is dropped.
    //   * 2 columns: name/value pairs, one field per row (an optional "Field,Value" header is skipped).
    // Quoted cells may contain commas.
    public static List<FormField> Parse(string csv)
    {
        var rows = csv.Split('\n')
            .Select(l => l.Trim('\r', ' '))
            .Where(l => l.Length > 0)
            .Select(SplitLine)
            .ToList();

        var fields = new List<FormField>();
        if (rows.Count == 0) return fields;

        if (rows[0].Count >= 3)
        {
            var header = rows[0].Select(h => h.Trim()).ToList();

            for (int r = 1; r < rows.Count; r++)
            {
                for (int c = 0; c < header.Count; c++)
                {
                    var column = string.IsNullOrWhiteSpace(header[c]) ? $"Column {c + 1}" : header[c];
                    var value = c < rows[r].Count ? rows[r][c].Trim() : "";
                    fields.Add(new FormField { Name = $"{column} (row {r})", Value = value });
                }
            }

            return fields;
        }

        foreach (var cells in rows)
        {
            if (cells.Count < 2) continue;

            bool isHeader = fields.Count == 0
                && cells[0].Trim().Equals("field", StringComparison.OrdinalIgnoreCase)
                && cells[1].Trim().Equals("value", StringComparison.OrdinalIgnoreCase);
            if (isHeader) continue;

            fields.Add(new FormField { Name = cells[0].Trim(), Value = cells[1].Trim() });
        }

        return fields;
    }

    private static List<string> SplitLine(string line)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (ch == ',' && !quoted) { cells.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }

        cells.Add(sb.ToString());
        return cells;
    }
}