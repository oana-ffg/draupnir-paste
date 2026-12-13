using System;
using System.IO;
using TesseractOCR;
using TesseractOCR.Enums;

namespace Draupnir;

internal static class LocalOcr
{
    // Only receive a bounded grayscale PNG re-encoded by the worker.
    internal static string Read(byte[] png)
    {
        string models = Path.Combine(AppContext.BaseDirectory, "tessdata");
        using var engine = new Engine(models, "eng+dan", EngineMode.LstmOnly);
        using var image = TesseractOCR.Pix.Image.LoadFromMemory(png);
        using var page = engine.Process(image, PageSegMode.SparseText);
        return page.Text;
    }
}
