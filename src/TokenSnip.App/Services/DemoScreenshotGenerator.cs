using SkiaSharp;

namespace TokenSnip.App.Services;

/// <summary>
/// Generates a realistic synthetic multi-pane desktop app screenshot in memory
/// so users can immediately explore TokenSnip's Cut-Map, layout trimming, empty-band
/// collapsing, secret redaction, and token savings without granting screen recording first.
/// </summary>
public static class DemoScreenshotGenerator
{
    public static byte[] GeneratePngBytes()
    {
        const int width = 1440;
        const int height = 900;

        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(18, 20, 26));

        using var typeface = SKTypeface.FromFamilyName("Inter")
            ?? SKTypeface.FromFamilyName("Helvetica")
            ?? SKTypeface.Default;
        using var monoTypeface = SKTypeface.FromFamilyName("Menlo")
            ?? SKTypeface.FromFamilyName("Consolas")
            ?? typeface;

        // 1. Top application chrome bar (54px tall)
        DrawRect(canvas, 0, 0, width, 54, new SKColor(24, 27, 35));
        DrawLine(canvas, 0, 54, width, 54, new SKColor(44, 50, 62), 1);

        // macOS traffic lights
        DrawCircle(canvas, 24, 27, 6, new SKColor(239, 68, 68));
        DrawCircle(canvas, 44, 27, 6, new SKColor(245, 158, 11));
        DrawCircle(canvas, 64, 27, 6, new SKColor(34, 197, 94));

        DrawText(canvas, "CloudOps Studio  /  Production  /  Checkout-API", 96, 32, typeface, 14, new SKColor(203, 213, 225));
        DrawRoundedRect(canvas, 1140, 14, 130, 26, 6, new SKColor(34, 40, 52));
        DrawText(canvas, "us-east-1  LIVE", 1158, 31, typeface, 12, new SKColor(56, 189, 248));
        DrawRoundedRect(canvas, 1286, 14, 120, 26, 6, new SKColor(34, 40, 52));
        DrawText(canvas, "Deploy v4.18", 1304, 31, typeface, 12, new SKColor(226, 232, 240));

        // 2. Left navigation sidebar (240px wide)
        DrawRect(canvas, 0, 54, 240, height - 54, new SKColor(22, 25, 32));
        DrawLine(canvas, 240, 54, 240, height, new SKColor(42, 48, 60), 1);

        DrawText(canvas, "NAVIGATION", 24, 92, typeface, 11, new SKColor(107, 114, 128));

        string[] navItems =
        [
            "Overview",
            "Deployments",
            "Live Incidents",
            "Service Logs",
            "Latency Metrics",
            "API Gateways",
            "Environment Secrets",
            "Billing & Quotas",
            "Team Settings"
        ];

        for (var i = 0; i < navItems.Length; i++)
        {
            var y = 116 + i * 38;
            if (i == 2)
            {
                DrawRoundedRect(canvas, 14, y - 18, 212, 30, 6, new SKColor(30, 54, 78));
                DrawText(canvas, navItems[i], 28, y + 2, typeface, 13.5f, new SKColor(56, 189, 248));
            }
            else
            {
                DrawText(canvas, navItems[i], 28, y + 2, typeface, 13.5f, new SKColor(148, 163, 184));
            }
        }

        // 3. Main pane header (with generous empty space around cards so empty-band collapsing shines)
        const int mainX = 292;
        const int mainW = 1096;

        DrawText(canvas, "Incident #4812 — Checkout Gateway Timeout", mainX, 112, typeface, 24, new SKColor(248, 250, 252));
        DrawText(canvas, "Detected 4 minutes ago  •  Cluster prod-checkout-02  •  Impact: 14.2% of POST /api/v2/orders", mainX, 138, typeface, 13, new SKColor(148, 163, 184));

        // 4. Alert / Error Banner (High-salience AlertOrError region)
        const int alertY = 186;
        DrawRoundedRect(canvas, mainX, alertY, mainW, 92, 10, new SKColor(54, 24, 24));
        DrawRoundedRectStroke(canvas, mainX, alertY, mainW, 92, 10, new SKColor(239, 68, 68), 2);
        DrawRoundedRect(canvas, mainX + 18, alertY + 18, 76, 22, 4, new SKColor(239, 68, 68));
        DrawText(canvas, "ERROR 502", mainX + 25, alertY + 33, typeface, 11.5f, SKColors.White);
        DrawText(canvas, "Upstream connection refused on payment-worker:8443 after 3 retries (timeout 5000ms)", mainX + 108, alertY + 34, typeface, 15, new SKColor(254, 226, 226));
        DrawText(canvas, "Failure rate exceeded 5.0% SLO threshold. Circuit breaker opened at 14:22:08 UTC.", mainX + 18, alertY + 66, typeface, 13, new SKColor(252, 165, 165));

        // Intentional clean empty vertical gap between alert and diagnostic cards (y: 280..360)

        // 5. Left-middle visual chart card (VisualGraphic region for Hybrid visual crop!)
        const int row2Y = 368;
        const int chartW = 500;
        const int cardH = 216;
        DrawRoundedRect(canvas, mainX, row2Y, chartW, cardH, 10, new SKColor(26, 30, 39));
        DrawRoundedRectStroke(canvas, mainX, row2Y, chartW, cardH, 10, new SKColor(46, 53, 68), 1);
        DrawText(canvas, "P99 Checkout Latency (ms)", mainX + 20, row2Y + 32, typeface, 15, new SKColor(241, 245, 249));
        DrawText(canvas, "Peak: 4,980 ms", mainX + 382, row2Y + 32, typeface, 12.5f, new SKColor(245, 158, 11));

        // Draw chart grid + bars + latency spike curve
        var chartLeft = mainX + 24;
        var chartBottom = row2Y + 184;
        var chartTop = row2Y + 62;
        for (var g = 0; g <= 3; g++)
        {
            var gy = chartTop + g * ((chartBottom - chartTop) / 3f);
            DrawLine(canvas, chartLeft, gy, mainX + chartW - 24, gy, new SKColor(42, 48, 60), 1);
        }

        int[] barHeights = [22, 26, 24, 28, 30, 27, 34, 48, 86, 114, 118, 106, 92, 64];
        for (var i = 0; i < barHeights.Length; i++)
        {
            var bx = chartLeft + 8 + i * 31;
            var bh = barHeights[i];
            var barColor = bh > 80
                ? new SKColor(239, 68, 68)
                : bh > 45
                    ? new SKColor(245, 158, 11)
                    : new SKColor(56, 189, 248);
            DrawRoundedRect(canvas, bx, chartBottom - bh, 20, bh, 3, barColor);
        }

        // Overlay trend line
        using var linePaint = new SKPaint
        {
            Color = new SKColor(34, 197, 94),
            StrokeWidth = 2.5f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var path = new SKPath();
        for (var i = 0; i < barHeights.Length; i++)
        {
            var px = chartLeft + 18 + i * 31;
            var py = chartBottom - barHeights[i] - 6;
            if (i == 0) path.MoveTo(px, py);
            else path.LineTo(px, py);
        }
        canvas.DrawPath(path, linePaint);

        // 6. Right-middle diagnostic trace + synthetic secret card (triggers SecretPatternScanner!)
        var traceX = mainX + chartW + 24;
        var traceW = mainW - chartW - 24;
        DrawRoundedRect(canvas, traceX, row2Y, traceW, cardH, 10, new SKColor(26, 30, 39));
        DrawRoundedRectStroke(canvas, traceX, row2Y, traceW, cardH, 10, new SKColor(46, 53, 68), 1);
        DrawText(canvas, "Worker Diagnostics & Environment", traceX + 20, row2Y + 32, typeface, 15, new SKColor(241, 245, 249));

        string[] logLines =
        [
            "14:22:07 WARN  Retry 3/3 POST https://pay.internal:8443/charge",
            "14:22:08 ERROR System.Net.Http.HttpRequestException: Timed out",
            "   at Checkout.GatewayClient.ChargeAsync(OrderCtx ctx) line 142",
            "ENV STRIPE_API_KEY=sk-live-9f8e7d6c5b4a3210fedcba9876543210",
            "ENV ONCALL_EMAIL=oncall-payments@acme-demo.io",
            "TIP: Increase pool MaxConnectionsPerServer from 16 to 64"
        ];

        for (var i = 0; i < logLines.Length; i++)
        {
            var ly = row2Y + 66 + i * 24;
            var color = i == 1
                ? new SKColor(248, 113, 113)
                : i is 3 or 4
                    ? new SKColor(251, 191, 36)
                    : i == 5
                        ? new SKColor(74, 222, 128)
                        : new SKColor(203, 213, 225);
            DrawText(canvas, logLines[i], traceX + 20, ly, monoTypeface, 12.5f, color);
        }

        // Intentional generous empty bottom space (y: 590..850) + subtle footer status bar
        DrawRect(canvas, 240, height - 34, width - 240, 34, new SKColor(22, 25, 32));
        DrawLine(canvas, 240, height - 34, width, height - 34, new SKColor(42, 48, 60), 1);
        DrawText(canvas, "Connected to prod-us-east-1  •  Auto-refresh: 15s", 264, height - 12, typeface, 11.5f, new SKColor(107, 114, 128));

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void DrawRect(SKCanvas canvas, float x, float y, float w, float h, SKColor color)
    {
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill };
        canvas.DrawRect(x, y, w, h, paint);
    }

    private static void DrawRoundedRect(SKCanvas canvas, float x, float y, float w, float h, float r, SKColor color)
    {
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawRoundRect(x, y, w, h, r, r, paint);
    }

    private static void DrawRoundedRectStroke(SKCanvas canvas, float x, float y, float w, float h, float r, SKColor color, float strokeWidth)
    {
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeWidth,
            IsAntialias = true
        };
        canvas.DrawRoundRect(x, y, w, h, r, r, paint);
    }

    private static void DrawLine(SKCanvas canvas, float x1, float y1, float x2, float y2, SKColor color, float strokeWidth)
    {
        using var paint = new SKPaint { Color = color, StrokeWidth = strokeWidth, IsAntialias = false };
        canvas.DrawLine(x1, y1, x2, y2, paint);
    }

    private static void DrawCircle(SKCanvas canvas, float cx, float cy, float r, SKColor color)
    {
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawCircle(cx, cy, r, paint);
    }

    private static void DrawText(SKCanvas canvas, string text, float x, float y, SKTypeface typeface, float fontSize, SKColor color)
    {
        using var font = new SKFont(typeface, fontSize) { Subpixel = true };
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, y, font, paint);
    }
}
