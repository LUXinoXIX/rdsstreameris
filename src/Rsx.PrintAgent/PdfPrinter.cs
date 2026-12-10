using System.Drawing;
using System.Drawing.Printing;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Rsx.PrintAgent;

/// <summary>
/// Tichá tlač PDF bez dialógu: stránky sa vykreslia vstavaným Windows PDF rendererom (Windows.Data.Pdf)
/// a pošlú na zvolenú tlačiareň cez System.Drawing.Printing.
/// </summary>
internal static class PdfPrinter
{
    private const int RenderDpi = 200;

    public static async Task<string> PrintAsync(byte[] pdf, string title, string? printerName)
    {
        using var ras = new InMemoryRandomAccessStream();
        await ras.WriteAsync(pdf.AsBuffer());
        ras.Seek(0);
        var doc = await PdfDocument.LoadFromStreamAsync(ras);
        if (doc.PageCount == 0) throw new InvalidOperationException("PDF neobsahuje žiadne strany.");

        var pages = new List<Bitmap>();
        try
        {
            for (uint i = 0; i < doc.PageCount; i++)
            {
                using var page = doc.GetPage(i);
                using var outStream = new InMemoryRandomAccessStream();
                var opts = new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Round(page.Size.Width / 96.0 * RenderDpi),
                    DestinationHeight = (uint)Math.Round(page.Size.Height / 96.0 * RenderDpi),
                };
                await page.RenderToStreamAsync(outStream, opts);
                outStream.Seek(0);
                using var net = outStream.AsStreamForRead();
                var bmp = new Bitmap(net);
                bmp.SetResolution(RenderDpi, RenderDpi);
                pages.Add(bmp);
            }

            return await Task.Run(() => Print(pages, title, printerName));
        }
        finally
        {
            foreach (var b in pages) b.Dispose();
        }
    }

    private static string Print(List<Bitmap> pages, string title, string? printerName)
    {
        using var pd = new PrintDocument { DocumentName = string.IsNullOrWhiteSpace(title) ? "Dokument z portálu" : title };
        pd.PrintController = new StandardPrintController(); // bez okna „Tlačí sa…“
        if (!string.IsNullOrEmpty(printerName))
        {
            pd.PrinterSettings.PrinterName = printerName;
            if (!pd.PrinterSettings.IsValid) throw new InvalidOperationException($"Tlačiareň „{printerName}“ nie je dostupná.");
        }
        int index = 0;
        pd.QueryPageSettings += (_, e) =>
        {
            var b = pages[Math.Min(index, pages.Count - 1)];
            e.PageSettings.Landscape = b.Width > b.Height;
        };
        pd.PrintPage += (_, e) =>
        {
            var b = pages[index];
            var g = e.Graphics!;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            // PageBounds sú v stotinách palca; prispôsobíme stranu na papier so zachovaním pomeru.
            var area = e.PageBounds;
            float wIn = b.Width / (float)RenderDpi * 100f, hIn = b.Height / (float)RenderDpi * 100f;
            float scale = Math.Min(area.Width / wIn, area.Height / hIn);
            float w = wIn * scale, h = hIn * scale;
            float x = area.Left + (area.Width - w) / 2f - e.PageSettings.HardMarginX;
            float y = area.Top + (area.Height - h) / 2f - e.PageSettings.HardMarginY;
            g.DrawImage(b, x, y, w, h);
            index++;
            e.HasMorePages = index < pages.Count;
        };
        pd.Print();
        return pd.PrinterSettings.PrinterName;
    }
}
