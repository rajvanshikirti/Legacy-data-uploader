using System.Collections.Generic;

namespace FormOCR.Core;

// One line of text found by the OCR engine.
public class OcrRegion
{
    public string Text { get; set; } = "";
    public double Confidence { get; set; }
    public int Page { get; set; } = 1;

    // Where the line sits on the page: [left, top, right, bottom] in pixels.
    // Null when the OCR service did not send positions.
    public double[]? Box { get; set; }
}

public class OcrDocumentResult
{
    public int Pages { get; set; } = 1;
    public List<OcrRegion> Regions { get; set; } = new();
}

// One extracted field. Confidence is null for data that didn't come from OCR
// (CSV rows, fields added by hand).
public class FormField
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public double? Confidence { get; set; }
    public int Page { get; set; } = 1;
    public bool Labeled { get; set; } = true;
}