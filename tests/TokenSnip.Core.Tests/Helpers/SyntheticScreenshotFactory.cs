using SkiaSharp;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Tests.Helpers;

public sealed record SyntheticScenario(
    string Name,
    byte[] PngBytes,
    OcrResult Ocr,
    int Width,
    int Height)
{
    public SKBitmap DecodeBitmap()
    {
        using var data = SKData.CreateCopy(PngBytes);
        return SKBitmap.Decode(data)
            ?? throw new InvalidOperationException($"Failed to decode synthetic PNG for scenario '{Name}'.");
    }
}

/// <summary>
/// Programmatically renders realistic desktop screenshots across common app layouts using SkiaSharp,
/// along with accurate ground-truth OCR blocks (and crisp readable typography for native OCR testing).
/// </summary>
public static class SyntheticScreenshotFactory
{
    private static SKTypeface DefaultSans => SKTypeface.FromFamilyName("Helvetica")
        ?? SKTypeface.FromFamilyName("Arial")
        ?? SKTypeface.Default;

    private static SKTypeface DefaultMono => SKTypeface.FromFamilyName("Menlo")
        ?? SKTypeface.FromFamilyName("Courier New")
        ?? SKTypeface.Default;

    /// <summary>
    /// 1440x900 dimmed backdrop (#181A20) with a centered bright dialog box (560x300, #FFFFFF)
    /// containing an error title, alert accent badge, message, and Cancel/Retry buttons.
    /// </summary>
    public static SyntheticScenario CreateModalDialog()
    {
        const int w = 1440;
        const int h = 900;
        const int cardW = 560;
        const int cardH = 300;
        const int cardX = (w - cardW) / 2; // 440
        const int cardY = (h - cardH) / 2; // 300

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColor.Parse("#181A20"));

        // Faint dimmed app blocks in backdrop (low luminance so backdrop stays clearly dimmed).
        using var dimBlockPaint = new SKPaint { Color = SKColor.Parse("#1F222A"), Style = SKPaintStyle.Fill };
        canvas.DrawRect(40, 36, 220, 28, dimBlockPaint);
        canvas.DrawRect(40, 96, 1360, 44, dimBlockPaint);
        canvas.DrawRect(40, 790, 480, 32, dimBlockPaint);

        // Bright centered modal card (560x300, #FFFFFF).
        using var cardPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        canvas.DrawRect(cardX, cardY, cardW, cardH, cardPaint);

        using var borderPaint = new SKPaint
        {
            Color = SKColor.Parse("#CBD5E1"),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2f
        };
        canvas.DrawRect(cardX, cardY, cardW, cardH, borderPaint);

        // Vivid red error icon badge next to the error title.
        using var errorBadgePaint = new SKPaint { Color = SKColor.Parse("#DC2626"), Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawCircle(cardX + 42, cardY + 54, 18, errorBadgePaint);

        var blocks = new List<OcrBlock>
        {
            // Dimmed backdrop text (should be trimmed/excluded at Balanced+)
            new("Workspace Settings - Dimmed Background", new PixelRect(44, 40, 210, 20), 0.88f)
        };

        // Modal title + body text
        using var titleFont = new SKFont(DefaultSans, 22f);
        using var bodyFont = new SKFont(DefaultSans, 16f);
        using var darkText = new SKPaint { Color = SKColor.Parse("#111827"), IsAntialias = true };
        using var mutedText = new SKPaint { Color = SKColor.Parse("#4B5563"), IsAntialias = true };

        const string title = "Error: Unable to save changes";
        canvas.DrawText(title, cardX + 74, cardY + 61, titleFont, darkText);
        blocks.Add(new OcrBlock(title, new PixelRect(cardX + 72, cardY + 40, 340, 26), 0.99f));

        const string body1 = "The remote server returned HTTP 503 Service Unavailable.";
        const string body2 = "Verify your network connection and retry the operation.";
        canvas.DrawText(body1, cardX + 36, cardY + 124, bodyFont, mutedText);
        canvas.DrawText(body2, cardX + 36, cardY + 154, bodyFont, mutedText);
        blocks.Add(new OcrBlock(body1, new PixelRect(cardX + 36, cardY + 108, 460, 22), 0.98f));
        blocks.Add(new OcrBlock(body2, new PixelRect(cardX + 36, cardY + 138, 440, 22), 0.98f));

        // Buttons: Cancel & Retry
        using var cancelBg = new SKPaint { Color = SKColor.Parse("#E5E7EB"), Style = SKPaintStyle.Fill };
        using var retryBg = new SKPaint { Color = SKColor.Parse("#2563EB"), Style = SKPaintStyle.Fill };
        using var whiteText = new SKPaint { Color = SKColors.White, IsAntialias = true };

        var cancelRect = new SKRect(cardX + 310, cardY + 226, cardX + 414, cardY + 266);
        var retryRect = new SKRect(cardX + 428, cardY + 226, cardX + 528, cardY + 266);
        canvas.DrawRect(cancelRect, cancelBg);
        canvas.DrawRect(retryRect, retryBg);
        canvas.DrawText("Cancel", cancelRect.Left + 24, cancelRect.Top + 26, bodyFont, darkText);
        canvas.DrawText("Retry", retryRect.Left + 28, retryRect.Top + 26, bodyFont, whiteText);

        blocks.Add(new OcrBlock("Cancel", new PixelRect((int)cancelRect.Left + 18, (int)cancelRect.Top + 10, 68, 22), 0.99f));
        blocks.Add(new OcrBlock("Retry", new PixelRect((int)retryRect.Left + 22, (int)retryRect.Top + 10, 56, 22), 0.99f));

        return new SyntheticScenario(
            "ModalDialog",
            EncodePng(bitmap),
            new OcrResult(blocks, TimeSpan.FromMilliseconds(12), "Synthetic"),
            w,
            h);
    }

    /// <summary>
    /// 1440x900 clean white page with wide empty left & right margins (>= 22% each side)
    /// and centered article paragraphs separated by tall blank vertical gaps.
    /// </summary>
    public static SyntheticScenario CreateCenteredDocument()
    {
        const int w = 1440;
        const int h = 900;
        // Left margin = 350px (24.3%), Right margin = 350px (24.3%), content width = 740px (51.4%)
        const int colX = 350;
        const int colW = 740;

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        using var headingFont = new SKFont(DefaultSans, 28f);
        using var subHeadingFont = new SKFont(DefaultSans, 20f);
        using var bodyFont = new SKFont(DefaultSans, 16f);
        using var headingPaint = new SKPaint { Color = SKColor.Parse("#0F172A"), IsAntialias = true };
        using var bodyPaint = new SKPaint { Color = SKColor.Parse("#334155"), IsAntialias = true };

        var blocks = new List<OcrBlock>();

        void DrawLine(string text, int y, SKFont font, SKPaint paint, int boxH)
        {
            canvas.DrawText(text, colX, y + boxH - 4, font, paint);
            blocks.Add(new OcrBlock(text, new PixelRect(colX, y, colW - 20, boxH), 0.98f));
        }

        // Section 1 (top, y = 70..190)
        DrawLine("Quarterly Architecture Review", 70, headingFont, headingPaint, 34);
        DrawLine("This document summarizes latency improvements across the indexing pipeline.", 120, bodyFont, bodyPaint, 22);
        DrawLine("Caching hot metadata frames reduced p99 response time by forty percent.", 152, bodyFont, bodyPaint, 22);

        // Tall blank vertical gap: y = 174..370 (~196px empty white band!)

        // Section 2 (middle, y = 370..480)
        DrawLine("Storage & Compaction Notes", 370, subHeadingFont, headingPaint, 26);
        DrawLine("Cold partitions are merged nightly with deterministic segment ordering.", 412, bodyFont, bodyPaint, 22);
        DrawLine("Checksums are validated before old segment files are unlinked from disk.", 444, bodyFont, bodyPaint, 22);

        // Tall blank vertical gap: y = 466..680 (~214px empty white band!)

        // Section 3 (bottom, y = 680..770)
        DrawLine("Next Steps", 680, subHeadingFont, headingPaint, 26);
        DrawLine("Roll out incremental compaction flags to canary nodes on Monday morning.", 720, bodyFont, bodyPaint, 22);

        return new SyntheticScenario(
            "CenteredDocument",
            EncodePng(bitmap),
            new OcrResult(blocks, TimeSpan.FromMilliseconds(14), "Synthetic"),
            w,
            h);
    }

    /// <summary>
    /// 1440x900 app window with top toolbar chrome (60px), dark left sidebar (280px),
    /// and light main workspace (#F8FAFC) with content + generous empty space.
    /// </summary>
    public static SyntheticScenario CreateSidebarAndMain()
    {
        const int w = 1440;
        const int h = 900;
        const int chromeH = 60;
        const int sidebarW = 280;

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColor.Parse("#F8FAFC"));

        // Top toolbar chrome (60px)
        using var chromePaint = new SKPaint { Color = SKColor.Parse("#E2E8F0"), Style = SKPaintStyle.Fill };
        canvas.DrawRect(0, 0, w, chromeH, chromePaint);
        using var dividerPaint = new SKPaint { Color = SKColor.Parse("#94A3B8"), Style = SKPaintStyle.Fill };
        canvas.DrawRect(0, chromeH - 2, w, 2, dividerPaint);

        // Dark left sidebar (280px)
        using var sidebarPaint = new SKPaint { Color = SKColor.Parse("#1E293B"), Style = SKPaintStyle.Fill };
        canvas.DrawRect(0, chromeH, sidebarW, h - chromeH, sidebarPaint);
        using var sidebarDivider = new SKPaint { Color = SKColor.Parse("#0F172A"), Style = SKPaintStyle.Fill };
        canvas.DrawRect(sidebarW - 1, chromeH, 2, h - chromeH, sidebarDivider);

        using var toolbarFont = new SKFont(DefaultSans, 15f);
        using var sidebarFont = new SKFont(DefaultSans, 15f);
        using var headingFont = new SKFont(DefaultSans, 24f);
        using var bodyFont = new SKFont(DefaultSans, 16f);

        using var darkPaint = new SKPaint { Color = SKColor.Parse("#0F172A"), IsAntialias = true };
        using var lightPaint = new SKPaint { Color = SKColor.Parse("#E2E8F0"), IsAntialias = true };
        using var bodyPaint = new SKPaint { Color = SKColor.Parse("#334155"), IsAntialias = true };

        var blocks = new List<OcrBlock>();

        // Toolbar items (inside chrome y=0..60)
        canvas.DrawText("Acme Workspace  |  Search...  |  Profile", 24, 36, toolbarFont, darkPaint);
        blocks.Add(new OcrBlock("Acme Workspace", new PixelRect(24, 18, 150, 22), 0.97f));
        blocks.Add(new OcrBlock("Search...", new PixelRect(210, 18, 90, 22), 0.96f));

        // Sidebar navigation items (inside x=0..280)
        string[] navItems = ["Inbox", "Projects", "Deployments", "Team Members", "Billing", "Preferences"];
        for (var i = 0; i < navItems.Length; i++)
        {
            var y = chromeH + 34 + i * 44;
            canvas.DrawText(navItems[i], 28, y + 18, sidebarFont, lightPaint);
            blocks.Add(new OcrBlock(navItems[i], new PixelRect(28, y, 160, 22), 0.97f));
        }

        // Main workspace content (x = 340..1020) with large blank vertical & right space
        var mainX = sidebarW + 60;
        canvas.DrawText("Release Checklist v2.4", mainX, 130, headingFont, darkPaint);
        blocks.Add(new OcrBlock("Release Checklist v2.4", new PixelRect(mainX, 102, 300, 32), 0.99f));

        canvas.DrawText("1. Verify database migration scripts against staging snapshot.", mainX, 180, bodyFont, bodyPaint);
        blocks.Add(new OcrBlock("1. Verify database migration scripts against staging snapshot.", new PixelRect(mainX, 162, 540, 22), 0.98f));

        canvas.DrawText("2. Confirm webhook signing certificates rotate cleanly.", mainX, 214, bodyFont, bodyPaint);
        blocks.Add(new OcrBlock("2. Confirm webhook signing certificates rotate cleanly.", new PixelRect(mainX, 196, 510, 22), 0.98f));

        // Tall empty vertical band in main area (y = 225..500)
        canvas.DrawText("3. Publish signed binaries and update changelog notes.", mainX, 530, bodyFont, bodyPaint);
        blocks.Add(new OcrBlock("3. Publish signed binaries and update changelog notes.", new PixelRect(mainX, 512, 510, 22), 0.98f));

        return new SyntheticScenario(
            "SidebarAndMain",
            EncodePng(bitmap),
            new OcrResult(blocks, TimeSpan.FromMilliseconds(15), "Synthetic"),
            w,
            h);
    }

    /// <summary>
    /// 1440x900 browser/app window with top tab+address chrome (84px) and bottom status bar (30px)
    /// framing a full-width content area without sidebars or centered margins.
    /// </summary>
    public static SyntheticScenario CreateBrowserOrAppChrome()
    {
        const int w = 1440;
        const int h = 900;
        const int topChromeH = 84;
        const int bottomChromeH = 30;

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        // Top browser chrome
        using var chromeBg = new SKPaint { Color = SKColor.Parse("#DEE2E6"), Style = SKPaintStyle.Fill };
        canvas.DrawRect(0, 0, w, topChromeH, chromeBg);
        using var urlBarBg = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        canvas.DrawRect(180, 46, 980, 28, urlBarBg);
        using var divider = new SKPaint { Color = SKColor.Parse("#94A3B8"), Style = SKPaintStyle.Fill };
        canvas.DrawRect(0, topChromeH - 2, w, 2, divider);

        // Bottom status bar chrome
        canvas.DrawRect(0, h - bottomChromeH, w, bottomChromeH, chromeBg);
        canvas.DrawRect(0, h - bottomChromeH, w, 2, divider);

        using var smallFont = new SKFont(DefaultSans, 14f);
        using var titleFont = new SKFont(DefaultSans, 26f);
        using var bodyFont = new SKFont(DefaultSans, 18f);
        using var darkPaint = new SKPaint { Color = SKColor.Parse("#111827"), IsAntialias = true };
        using var bodyPaint = new SKPaint { Color = SKColor.Parse("#374151"), IsAntialias = true };

        var blocks = new List<OcrBlock>();

        canvas.DrawText("https://status.example.org/incidents/2026", 196, 65, smallFont, darkPaint);
        blocks.Add(new OcrBlock("https://status.example.org/incidents/2026", new PixelRect(194, 50, 340, 20), 0.97f));

        // Full-width content (spanning X=40..1360 so neither centered margins nor sidebar exist; only 3 lines so not dense terminal).
        canvas.DrawText("Global Service Status Overview", 44, 150, titleFont, darkPaint);
        blocks.Add(new OcrBlock("Global Service Status Overview", new PixelRect(44, 122, 460, 34), 0.99f));

        canvas.DrawText("All primary API regions are operating normally with sub-50ms median latency across North America and Europe.", 44, 220, bodyFont, bodyPaint);
        blocks.Add(new OcrBlock("All primary API regions are operating normally with sub-50ms median latency across North America and Europe.", new PixelRect(44, 198, 1280, 26), 0.98f));

        canvas.DrawText("Scheduled maintenance window for EU-West storage replicas begins Sunday at 02:00 UTC.", 44, 300, bodyFont, bodyPaint);
        blocks.Add(new OcrBlock("Scheduled maintenance window for EU-West storage replicas begins Sunday at 02:00 UTC.", new PixelRect(44, 278, 1120, 26), 0.98f));

        // Bottom status bar text
        canvas.DrawText("Connected  |  UTF-8  |  Ln 1, Col 1", 24, h - 9, smallFont, darkPaint);
        blocks.Add(new OcrBlock("Connected | UTF-8", new PixelRect(24, h - 24, 180, 18), 0.95f));

        return new SyntheticScenario(
            "BrowserOrAppChrome",
            EncodePng(bitmap),
            new OcrResult(blocks, TimeSpan.FromMilliseconds(12), "Synthetic"),
            w,
            h);
    }

    /// <summary>
    /// 1440x900 dashboard with 4 distinct visual cards/charts (colorful bar chart, line chart,
    /// KPI metric cards, and data table) separated by empty padding.
    /// </summary>
    public static SyntheticScenario CreateMultiPaneDashboard()
    {
        const int w = 1440;
        const int h = 900;

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColor.Parse("#E8EDF3")); // Dashboard canvas gutter color

        var card1 = new SKRect(60, 60, 680, 410);    // Top-left: Bar chart
        var card2 = new SKRect(760, 60, 1380, 410);  // Top-right: Line chart
        var card3 = new SKRect(60, 490, 680, 840);   // Bottom-left: KPI cards
        var card4 = new SKRect(760, 490, 1380, 840); // Bottom-right: Data table

        using var cardFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var cardStroke = new SKPaint { Color = SKColor.Parse("#CBD5E1"), Style = SKPaintStyle.Stroke, StrokeWidth = 2f };

        foreach (var card in new[] { card1, card2, card3, card4 })
        {
            canvas.DrawRect(card, cardFill);
            canvas.DrawRect(card, cardStroke);
        }

        using var titleFont = new SKFont(DefaultSans, 18f);
        using var smallFont = new SKFont(DefaultSans, 14f);
        using var darkPaint = new SKPaint { Color = SKColor.Parse("#0F172A"), IsAntialias = true };

        var blocks = new List<OcrBlock>();

        // Card 1: Colorful Bar Chart
        canvas.DrawText("Monthly Revenue by Region", card1.Left + 24, card1.Top + 34, titleFont, darkPaint);
        blocks.Add(new OcrBlock("Monthly Revenue by Region", new PixelRect((int)card1.Left + 24, (int)card1.Top + 14, 250, 24), 0.98f));

        SKColor[] barColors =
        [
            SKColor.Parse("#2563EB"),
            SKColor.Parse("#10B981"),
            SKColor.Parse("#F59E0B"),
            SKColor.Parse("#8B5CF6"),
            SKColor.Parse("#EC4899"),
            SKColor.Parse("#06B6D4")
        ];
        int[] barHeights = [140, 210, 175, 240, 190, 225];
        using var axisPaint = new SKPaint { Color = SKColor.Parse("#64748B"), StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
        canvas.DrawLine(card1.Left + 44, card1.Bottom - 40, card1.Right - 36, card1.Bottom - 40, axisPaint);
        canvas.DrawLine(card1.Left + 44, card1.Top + 66, card1.Left + 44, card1.Bottom - 40, axisPaint);

        for (var i = 0; i < barColors.Length; i++)
        {
            using var barPaint = new SKPaint { Color = barColors[i], Style = SKPaintStyle.Fill };
            var bx = card1.Left + 74 + i * 82;
            var bh = barHeights[i];
            canvas.DrawRect(bx, card1.Bottom - 40 - bh, 52, bh, barPaint);
        }

        // Card 2: Colorful Multi-Series Line Chart
        canvas.DrawText("Request Latency (ms)", card2.Left + 24, card2.Top + 34, titleFont, darkPaint);
        blocks.Add(new OcrBlock("Request Latency (ms)", new PixelRect((int)card2.Left + 24, (int)card2.Top + 14, 210, 24), 0.98f));

        using var gridPaint = new SKPaint { Color = SKColor.Parse("#E2E8F0"), StrokeWidth = 1.5f, Style = SKPaintStyle.Stroke };
        for (var g = 0; g < 5; g++)
        {
            var gy = card2.Top + 76 + g * 56;
            canvas.DrawLine(card2.Left + 36, gy, card2.Right - 36, gy, gridPaint);
        }

        using var linePath1 = new SKPath();
        using var linePath2 = new SKPath();
        float[] pts1 = [240, 210, 180, 195, 130, 145, 95, 110, 80];
        float[] pts2 = [270, 250, 260, 220, 230, 190, 200, 165, 150];
        for (var i = 0; i < pts1.Length; i++)
        {
            var px = card2.Left + 48 + i * 64;
            var py1 = card2.Top + pts1[i];
            var py2 = card2.Top + pts2[i];
            if (i == 0)
            {
                linePath1.MoveTo(px, py1);
                linePath2.MoveTo(px, py2);
            }
            else
            {
                linePath1.LineTo(px, py1);
                linePath2.LineTo(px, py2);
            }
        }

        using var series1 = new SKPaint { Color = SKColor.Parse("#0EA5E9"), StrokeWidth = 4f, Style = SKPaintStyle.Stroke, IsAntialias = true };
        using var series2 = new SKPaint { Color = SKColor.Parse("#EF4444"), StrokeWidth = 4f, Style = SKPaintStyle.Stroke, IsAntialias = true };
        canvas.DrawPath(linePath1, series1);
        canvas.DrawPath(linePath2, series2);

        // Card 3: KPI Metric Sub-cards with colorful accents
        canvas.DrawText("Key Performance Indicators", card3.Left + 24, card3.Top + 34, titleFont, darkPaint);
        blocks.Add(new OcrBlock("Key Performance Indicators", new PixelRect((int)card3.Left + 24, (int)card3.Top + 14, 260, 24), 0.98f));

        using var kpi1Bg = new SKPaint { Color = SKColor.Parse("#DBEAFE"), Style = SKPaintStyle.Fill };
        using var kpi2Bg = new SKPaint { Color = SKColor.Parse("#D1FAE5"), Style = SKPaintStyle.Fill };
        using var kpi3Bg = new SKPaint { Color = SKColor.Parse("#FEF3C7"), Style = SKPaintStyle.Fill };
        using var kpi4Bg = new SKPaint { Color = SKColor.Parse("#FCE7F3"), Style = SKPaintStyle.Fill };

        canvas.DrawRect(card3.Left + 28, card3.Top + 62, 268, 118, kpi1Bg);
        canvas.DrawRect(card3.Left + 320, card3.Top + 62, 268, 118, kpi2Bg);
        canvas.DrawRect(card3.Left + 28, card3.Top + 202, 268, 118, kpi3Bg);
        canvas.DrawRect(card3.Left + 320, card3.Top + 202, 268, 118, kpi4Bg);

        using var kpiFont = new SKFont(DefaultSans, 28f);
        canvas.DrawText("99.98%", card3.Left + 48, card3.Top + 130, kpiFont, darkPaint);
        canvas.DrawText("$1.42M", card3.Left + 340, card3.Top + 130, kpiFont, darkPaint);
        blocks.Add(new OcrBlock("99.98%", new PixelRect((int)card3.Left + 48, (int)card3.Top + 100, 120, 34), 0.99f));
        blocks.Add(new OcrBlock("$1.42M", new PixelRect((int)card3.Left + 340, (int)card3.Top + 100, 120, 34), 0.99f));

        // Card 4: Data Table with alternating stripes & status pills
        canvas.DrawText("Active Cluster Nodes", card4.Left + 24, card4.Top + 34, titleFont, darkPaint);
        blocks.Add(new OcrBlock("Active Cluster Nodes", new PixelRect((int)card4.Left + 24, (int)card4.Top + 14, 210, 24), 0.98f));

        using var stripePaint = new SKPaint { Color = SKColor.Parse("#F1F5F9"), Style = SKPaintStyle.Fill };
        using var greenPill = new SKPaint { Color = SKColor.Parse("#16A34A"), Style = SKPaintStyle.Fill };
        using var amberPill = new SKPaint { Color = SKColor.Parse("#D97706"), Style = SKPaintStyle.Fill };

        string[] nodes = ["us-east-01", "us-west-02", "eu-central-01", "ap-south-03", "ca-central-01"];
        for (var i = 0; i < nodes.Length; i++)
        {
            var ry = card4.Top + 64 + i * 52;
            if (i % 2 == 0)
            {
                canvas.DrawRect(card4.Left + 24, ry, card4.Width - 48, 42, stripePaint);
            }

            canvas.DrawText(nodes[i], card4.Left + 36, ry + 26, smallFont, darkPaint);
            canvas.DrawRect(card4.Right - 140, ry + 10, 96, 22, i == 3 ? amberPill : greenPill);
            blocks.Add(new OcrBlock(nodes[i], new PixelRect((int)card4.Left + 36, (int)ry + 10, 130, 20), 0.97f));
        }

        return new SyntheticScenario(
            "MultiPaneDashboard",
            EncodePng(bitmap),
            new OcrResult(blocks, TimeSpan.FromMilliseconds(18), "Synthetic"),
            w,
            h);
    }

    /// <summary>
    /// 1440x900 dark terminal/editor (#1E1E1E) with dense monospaced lines on the left,
    /// large blank space on the right and bottom, and vivid red error lines.
    /// </summary>
    public static SyntheticScenario CreateDenseTextOrTerminal()
    {
        const int w = 1440;
        const int h = 900;

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColor.Parse("#1E1E1E"));

        using var monoFont = new SKFont(DefaultMono, 15f);
        using var normalPaint = new SKPaint { Color = SKColor.Parse("#D4D4D4"), IsAntialias = true };
        using var dimPaint = new SKPaint { Color = SKColor.Parse("#9CDCFE"), IsAntialias = true };
        using var errorPaint = new SKPaint { Color = SKColor.Parse("#FF3B30"), IsAntialias = true };
        using var errorHighlight = new SKPaint { Color = SKColor.Parse("#5A1D1D"), Style = SKPaintStyle.Fill };

        var lines = new (string Text, bool IsError)[]
        {
            ("$ dotnet build src/TokenSnip.Core/TokenSnip.Core.csproj", false),
            ("MSBuild version 17.14.0+net11 for .NET", false),
            ("  Determining projects to restore...", false),
            ("  All projects are up-to-date for restore.", false),
            ("  Compiling Services/LayoutDetector.cs", false),
            ("  Compiling Services/BandCollapser.cs", false),
            ("  Compiling Services/ImageCompactor.cs", false),
            ("src/TokenSnip.Core/Services/ImageCompactor.cs(142,19): error CS0103: The name 'snapFactor' does not exist in the current context", true),
            ("src/TokenSnip.Core/Services/ImageCompactor.cs(188,24): error CS0103: The name 'tileLimit' does not exist in the current context", true),
            ("  Compiling Services/TokenEstimator.cs", false),
            ("  Compiling Services/MarkdownFormatter.cs", false),
            ("Build FAILED.", true),
            ("    0 Warning(s)", false),
            ("    2 Error(s)", true),
            ("Time Elapsed 00:00:01.42", false)
        };

        var blocks = new List<OcrBlock>(lines.Length);
        const int startX = 28;
        const int startY = 32;
        const int lineStep = 28;

        for (var i = 0; i < lines.Length; i++)
        {
            var y = startY + i * lineStep;
            var (text, isError) = lines[i];
            var textW = Math.Clamp((int)Math.Ceiling(monoFont.MeasureText(text)) + 8, 80, 960);

            if (isError)
            {
                canvas.DrawRect(startX - 4, y - 2, textW + 8, 22, errorHighlight);
            }

            var paint = isError ? errorPaint : (i == 0 ? dimPaint : normalPaint);
            canvas.DrawText(text, startX, y + 15, monoFont, paint);
            blocks.Add(new OcrBlock(text, new PixelRect(startX, y, textW, 20), 0.98f));
        }

        return new SyntheticScenario(
            "DenseTextOrTerminal",
            EncodePng(bitmap),
            new OcrResult(blocks, TimeSpan.FromMilliseconds(16), "Synthetic"),
            w,
            h);
    }

    /// <summary>
    /// Clean high-contrast 900x320 PNG rendered with crisp large sans/monospace text
    /// for real macOS Apple Vision OCR integration testing.
    /// </summary>
    public static SyntheticScenario CreateReadableOcrTestCard()
    {
        const int w = 900;
        const int h = 320;

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        using var headerFont = new SKFont(DefaultSans, 42f);
        using var errorFont = new SKFont(DefaultSans, 36f);
        using var keyFont = new SKFont(DefaultMono, 32f);

        using var blackPaint = new SKPaint { Color = SKColor.Parse("#111111"), IsAntialias = true };
        using var redPaint = new SKPaint { Color = SKColor.Parse("#B91C1C"), IsAntialias = true };

        canvas.DrawText("TokenSnip OCR Test", 56, 92, headerFont, blackPaint);
        canvas.DrawText("ERROR 502 Bad Gateway", 56, 178, errorFont, redPaint);
        canvas.DrawText("sk-test-1234567890abcdef1234", 56, 260, keyFont, blackPaint);

        var expectedBlocks = new List<OcrBlock>
        {
            new("TokenSnip OCR Test", new PixelRect(56, 52, 420, 48), 1.0f),
            new("ERROR 502 Bad Gateway", new PixelRect(56, 142, 460, 42), 1.0f),
            new("sk-test-1234567890abcdef1234", new PixelRect(56, 228, 560, 38), 1.0f)
        };

        return new SyntheticScenario(
            "ReadableOcrTestCard",
            EncodePng(bitmap),
            new OcrResult(expectedBlocks, TimeSpan.Zero, "SyntheticGroundTruth"),
            w,
            h);
    }

    /// <summary>
    /// Creates a crisp document containing a vivid cyan (#00FFFF) box with an API secret
    /// and a vivid magenta (#FF00FF) box with normal text, allowing deterministic verification
    /// that permanent pixel redaction destroys original pixels completely.
    /// </summary>
    public static (SyntheticScenario Scenario, PixelRect SecretBox, PixelRect NormalBox, string RawSecret) CreateRedactionVerificationCard()
    {
        const int w = 960;
        const int h = 420;
        const string rawSecret = "sk-proj-9876543210abcdefABCDEF9999";

        var secretBox = new PixelRect(80, 140, 560, 48);
        var normalBox = new PixelRect(80, 240, 420, 48);

        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        // Draw textured edge markers so outer margin trimming keeps full frame predictable.
        using var borderPaint = new SKPaint { Color = SKColor.Parse("#334155"), Style = SKPaintStyle.Stroke, StrokeWidth = 4f };
        canvas.DrawRect(4, 4, w - 8, h - 8, borderPaint);

        // Vivid cyan secret box (high G & B channels, zero R -> easily distinguishable from black/gray redaction).
        using var cyanFill = new SKPaint { Color = new SKColor(0, 255, 255), Style = SKPaintStyle.Fill };
        canvas.DrawRect(secretBox.X, secretBox.Y, secretBox.Width, secretBox.Height, cyanFill);

        // Vivid magenta normal box (high R & B channels -> easily distinguishable from black/gray redaction).
        using var magentaFill = new SKPaint { Color = new SKColor(255, 0, 255), Style = SKPaintStyle.Fill };
        canvas.DrawRect(normalBox.X, normalBox.Y, normalBox.Width, normalBox.Height, magentaFill);

        using var font = new SKFont(DefaultMono, 20f);
        using var textPaint = new SKPaint { Color = SKColor.Parse("#111111"), IsAntialias = true };

        canvas.DrawText("Production Configuration", 80, 82, font, textPaint);
        canvas.DrawText($"OPENAI_API_KEY={rawSecret}", secretBox.X + 12, secretBox.Y + 31, font, textPaint);
        canvas.DrawText("ENVIRONMENT=staging-west", normalBox.X + 12, normalBox.Y + 31, font, textPaint);

        var blocks = new List<OcrBlock>
        {
            new("Production Configuration", new PixelRect(80, 58, 300, 28), 0.99f),
            new($"OPENAI_API_KEY={rawSecret}", secretBox, 0.99f),
            new("ENVIRONMENT=staging-west", normalBox, 0.99f)
        };

        var scenario = new SyntheticScenario(
            "RedactionVerificationCard",
            EncodePng(bitmap),
            new OcrResult(blocks, TimeSpan.FromMilliseconds(5), "Synthetic"),
            w,
            h);

        return (scenario, secretBox, normalBox, rawSecret);
    }

    /// <summary>
    /// Creates a dense checkerboard/textured image of exact dimensions (no uniform margins or bands)
    /// to test AI tile boundary snapping cleanly in isolation.
    /// </summary>
    public static SyntheticScenario CreateDenseTexturedCard(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColor.Parse("#1F2937"));

        using var tileA = new SKPaint { Color = SKColor.Parse("#3B82F6"), Style = SKPaintStyle.Fill };
        using var tileB = new SKPaint { Color = SKColor.Parse("#10B981"), Style = SKPaintStyle.Fill };
        using var tileC = new SKPaint { Color = SKColor.Parse("#F59E0B"), Style = SKPaintStyle.Fill };

        const int cell = 24;
        for (var y = 0; y < height; y += cell)
        {
            for (var x = 0; x < width; x += cell)
            {
                var idx = ((x / cell) + (y / cell)) % 3;
                var paint = idx == 0 ? tileA : (idx == 1 ? tileB : tileC);
                canvas.DrawRect(x + 2, y + 2, cell - 4, cell - 4, paint);
            }
        }

        // No OCR blocks so downscaling is governed purely by edge caps + tile snapping.
        return new SyntheticScenario(
            $"DenseTextured_{width}x{height}",
            EncodePng(bitmap),
            OcrResult.Empty("Synthetic"),
            width,
            height);
    }

    public static byte[] EncodePng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Failed to encode synthetic bitmap to PNG.");
        return data.ToArray();
    }
}
