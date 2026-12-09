using FormOCR.Core;

namespace FormOCR.Tests;

public class FormParserTests
{
    private static OcrRegion Region(string text, double confidence = 0.95, int page = 1, params double[] box) =>
        new() { Text = text, Confidence = confidence, Page = page, Box = box.Length == 4 ? box : null };

    [Fact]
    public void Parse_InlineLabelAndTimeValue_SplitsLabelButNotTime()
    {
        var regions = new[]
        {
            Region("Operator: Jamie", 0.96, 1, 10, 10, 180, 30),
            Region("Shift start 10:30", 0.92, 1, 10, 50, 180, 70)
        };

        var fields = FormLineParser.Parse(regions);

        Assert.Equal(2, fields.Count);
        Assert.Equal("Operator", fields[0].Name);
        Assert.Equal("Jamie", fields[0].Value);
        Assert.True(fields[0].Labeled);

        Assert.Equal("Text 1", fields[1].Name);
        Assert.Equal("Shift start 10:30", fields[1].Value);
        Assert.False(fields[1].Labeled);
    }

    [Fact]
    public void Parse_WithLayoutBoxes_PairsSameRowRightAndBelowAndFlagsMissing()
    {
        var regions = new[]
        {
            Region("Operator:", 0.98, 1, 10, 10, 100, 30),
            Region("Jamie", 0.91, 1, 120, 12, 200, 30),
            Region("Notes:", 0.95, 1, 10, 60, 80, 80),
            Region("Valve leaking", 0.88, 1, 12, 88, 150, 108),
            Region("Inspector:", 0.99, 1, 10, 140, 110, 160)
        };

        var fields = FormLineParser.Parse(regions);

        Assert.Collection(fields,
            f =>
            {
                Assert.Equal("Operator", f.Name);
                Assert.Equal("Jamie", f.Value);
                Assert.Equal(0.91, f.Confidence!.Value, 3);
            },
            f =>
            {
                Assert.Equal("Notes", f.Name);
                Assert.Equal("Valve leaking", f.Value);
                Assert.Equal(0.88, f.Confidence!.Value, 3);
            },
            f =>
            {
                Assert.Equal("Inspector", f.Name);
                Assert.Equal("", f.Value);
                Assert.Equal(0, f.Confidence);
            });
    }

    [Fact]
    public void Parse_DoesNotPairAcrossPages()
    {
        var regions = new[]
        {
            Region("Operator:", 0.99, 1, 10, 10, 100, 30),
            Region("Jamie", 0.95, 2, 120, 12, 200, 30)
        };

        var fields = FormLineParser.Parse(regions);

        Assert.Equal(2, fields.Count);
        Assert.Equal("Operator", fields[0].Name);
        Assert.Equal("", fields[0].Value);
        Assert.Equal(0, fields[0].Confidence);
        Assert.Equal(1, fields[0].Page);

        Assert.Equal("Text 1", fields[1].Name);
        Assert.Equal("Jamie", fields[1].Value);
        Assert.Equal(2, fields[1].Page);
        Assert.False(fields[1].Labeled);
    }

    [Fact]
    public void Parse_WithoutBoxes_FallsBackToOrderPairing()
    {
        var regions = new[]
        {
            Region("Machine:", 0.95, 1),
            Region("LATHE-02", 0.85, 1),
            Region("Standalone note", 0.90, 1)
        };

        var fields = FormLineParser.Parse(regions);

        Assert.Collection(fields,
            f =>
            {
                Assert.Equal("Machine", f.Name);
                Assert.Equal("LATHE-02", f.Value);
                Assert.Equal(0.85, f.Confidence!.Value, 3);
            },
            f =>
            {
                Assert.Equal("Text 1", f.Name);
                Assert.Equal("Standalone note", f.Value);
                Assert.False(f.Labeled);
            });
    }

    [Fact]
    public void CsvFieldParser_TwoColumnsWithHeaderAndQuotedCommas()
    {
        var csv = "Field,Value\r\nOperator,\"Rivera, Sam\"\r\nMachine,LATHE-02\r\n";

        var fields = CsvFieldParser.Parse(csv);

        Assert.Collection(fields,
            f =>
            {
                Assert.Equal("Operator", f.Name);
                Assert.Equal("Rivera, Sam", f.Value);
                Assert.Null(f.Confidence);
            },
            f =>
            {
                Assert.Equal("Machine", f.Name);
                Assert.Equal("LATHE-02", f.Value);
            });
    }

    [Fact]
    public void CsvFieldParser_MultiColumnTable_ExpandsColumnRows()
    {
        var csv = "Operator,Machine,Status\nJamie,MILL-01,OK\nSam,LATHE-02,WARN";

        var fields = CsvFieldParser.Parse(csv);

        Assert.Equal(6, fields.Count);
        Assert.Equal("Operator (row 1)", fields[0].Name);
        Assert.Equal("Jamie", fields[0].Value);
        Assert.Equal("Status (row 2)", fields[5].Name);
        Assert.Equal("WARN", fields[5].Value);
    }
}
