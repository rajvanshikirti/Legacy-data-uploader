using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.IO;

namespace FormOCR.Core;

public interface IDocumentOcrEngine
{
    Task<OcrDocumentResult> RecognizeAsync(Stream content, string fileName, CancellationToken ct = default);
    Task<bool> IsHealthyAsync(CancellationToken ct = default);
}