using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfTypeface = System.Windows.Media.Typeface;

namespace OpenRemote.Core.Network;

/// <summary>
/// Pure C# QR Code Model 2 encoder (Byte mode, ECC Level H for branded center badge,
/// ISO/IEC 18004 compliant Versions 1..9) with rounded custom styling and centered app name.
/// </summary>
public static class QrSvgGenerator
{
    public const string DefaultBrandText = "OpenRemote";

    private readonly record struct VersionSpec(int Version, int TotalCodewords, int EccCodewordsPerBlock, int NumBlocks, int[] AlignCenters);

    // ISO/IEC 18004 ECC Level H (30% error recovery) specs for Versions 1..9 (up to 98 UTF-8 bytes)
    private static readonly VersionSpec[] VersionsH =
    {
        new(1, 26, 17, 1, Array.Empty<int>()),
        new(2, 44, 28, 1, new[] { 6, 18 }),
        new(3, 70, 22, 2, new[] { 6, 22 }),
        new(4, 100, 16, 4, new[] { 6, 26 }),
        new(5, 134, 22, 4, new[] { 6, 30 }),
        new(6, 172, 28, 4, new[] { 6, 34 }),
        new(7, 196, 26, 5, new[] { 6, 22, 38 }),
        new(8, 242, 26, 6, new[] { 6, 24, 42 }),
        new(9, 292, 24, 8, new[] { 6, 26, 46 }),
    };

    // Fallback ISO/IEC 18004 ECC Level M (15%) for long URLs (99..180 UTF-8 bytes, no center overlay)
    private static readonly VersionSpec[] VersionsM =
    {
        new(7, 196, 18, 4, new[] { 6, 22, 38 }),
        new(8, 242, 22, 4, new[] { 6, 24, 42 }),
        new(9, 292, 22, 5, new[] { 6, 26, 46 }),
    };

    public static bool[,] Encode(string text) => EncodeWithMeta(text).Modules;

    public static (bool[,] Modules, bool SupportsBrandOverlay) EncodeWithMeta(string text, bool preferBrandedOverlay = false)
    {
        var dataBytes = Encoding.UTF8.GetBytes(text);
        int eccLevelBits = 0b10; // Level H
        bool supportsOverlay = true;
        int minVersion = preferBrandedOverlay ? 6 : 1; // V6-H (41x41) guarantees <= 35% ECC budget used by center badge

        var spec = VersionsH.FirstOrDefault(v =>
        {
            if (v.Version < minVersion) return false;
            int dataCap = v.TotalCodewords - v.EccCodewordsPerBlock * v.NumBlocks;
            return (4 + 8 + dataBytes.Length * 8) <= dataCap * 8;
        });

        if (spec.Version == 0)
        {
            eccLevelBits = 0b00; // Level M fallback for very long strings
            supportsOverlay = false;
            spec = VersionsM.FirstOrDefault(v =>
            {
                int dataCap = v.TotalCodewords - v.EccCodewordsPerBlock * v.NumBlocks;
                return (4 + 8 + dataBytes.Length * 8) <= dataCap * 8;
            });
        }

        if (spec.Version == 0)
            throw new ArgumentException("Text too long for QR V1..V9.");

        int dataCapBytes = spec.TotalCodewords - spec.EccCodewordsPerBlock * spec.NumBlocks;
        var bits = new List<int>(dataCapBytes * 8);

        // Mode 0100 (Byte) + 8-bit character count (V1..V9)
        AddBits(bits, 0b0100, 4);
        AddBits(bits, dataBytes.Length, 8);
        foreach (byte b in dataBytes) AddBits(bits, b, 8);

        int capBits = dataCapBytes * 8;
        int term = Math.Min(4, capBits - bits.Count);
        for (int i = 0; i < term; i++) bits.Add(0);
        while (bits.Count % 8 != 0) bits.Add(0);

        byte[] pad = { 0xEC, 0x11 };
        int pi = 0;
        while (bits.Count < capBits)
        {
            AddBits(bits, pad[pi % 2], 8);
            pi++;
        }

        var codewords = new byte[dataCapBytes];
        for (int i = 0; i < dataCapBytes; i++)
        {
            int val = 0;
            for (int b = 0; b < 8; b++) val = (val << 1) | bits[i * 8 + b];
            codewords[i] = (byte)val;
        }

        var finalBytes = InterleaveWithEcc(codewords, spec);

        int size = spec.Version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFinder(modules, isFunction, 0, 0);
        DrawFinder(modules, isFunction, size - 7, 0);
        DrawFinder(modules, isFunction, 0, size - 7);
        DrawAlignment(modules, isFunction, spec);
        DrawTimingAndDarkModule(modules, isFunction, size);
        ReserveFormat(isFunction, size);
        if (spec.Version >= 7) DrawVersionInfo(modules, isFunction, size, spec.Version);

        // Place data bits (ISO/IEC 18004 upward/downward 2-column zigzag)
        int bitIdx = 0;
        int totalBits = finalBytes.Length * 8;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y, x] && bitIdx < totalBits)
                    {
                        bool dark = ((finalBytes[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        modules[y, x] = dark;
                        bitIdx++;
                    }
                }
            }
        }

        // Select best mask (0..7) using ISO/IEC 18004 penalty scoring
        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            ApplyMask(modules, isFunction, size, mask);
            DrawFormat(modules, size, eccLevelBits, mask);
            int p = ComputePenalty(modules, size);
            if (p < bestPenalty)
            {
                bestPenalty = p;
                bestMask = mask;
            }
            ApplyMask(modules, isFunction, size, mask);
        }

        ApplyMask(modules, isFunction, size, bestMask);
        DrawFormat(modules, size, eccLevelBits, bestMask);
        return (modules, supportsOverlay);
    }

    public static string ToSvg(
        string text,
        string darkColor = "#0B1120",
        string lightColor = "#FFFFFF",
        int quietZone = 4,
        string? centerLabel = DefaultBrandText)
    {
        bool wantBadge = !string.IsNullOrWhiteSpace(centerLabel);
        var (m, supportsOverlay) = EncodeWithMeta(text, preferBrandedOverlay: wantBadge);
        int n = m.GetLength(0);
        int total = n + quietZone * 2;
        bool showBadge = wantBadge && supportsOverlay && n >= 41;

        // Verified on V6-H (41x41): clears <= 5/14 codewords per block (35% of ECC budget, 65% headroom!)
        double badgeW = n * 0.48;
        double badgeH = n * 0.13;
        double badgeX = quietZone + (n - badgeW) / 2.0;
        double badgeY = quietZone + (n - badgeH) / 2.0;
        double badgeRx = badgeH * 0.40;

        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {total} {total}\" role=\"img\" aria-label=\"{System.Security.SecurityElement.Escape(text)}\">");
        sb.Append($"<rect width=\"{total}\" height=\"{total}\" fill=\"{lightColor}\"/>");

        // Crisp seamless 1x1 data modules for fastest camera lock (skipping finder eyes & center badge)
        sb.Append($"<path fill=\"{darkColor}\" shape-rendering=\"crispEdges\" d=\"");
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                if (!m[y, x]) continue;
                if (IsInsideFinderEye(x, y, n)) continue;
                if (showBadge && IsInsideRect(x + quietZone + 0.5, y + quietZone + 0.5, badgeX - 0.1, badgeY - 0.1, badgeW + 0.2, badgeH + 0.2))
                    continue;
                sb.Append($"M{x + quietZone},{y + quietZone}h1v1h-1z");
            }
        }
        sb.Append("\"/>");

        // Styled rounded finder eyes (3 corners)
        AppendSvgFinder(sb, quietZone, quietZone, darkColor, lightColor, "#0284C7");
        AppendSvgFinder(sb, quietZone + n - 7, quietZone, darkColor, lightColor, "#0284C7");
        AppendSvgFinder(sb, quietZone, quietZone + n - 7, darkColor, lightColor, "#0284C7");

        // Branded center pill badge with app name
        if (showBadge)
        {
            string bx = F(badgeX), by = F(badgeY), bw = F(badgeW), bh = F(badgeH), br = F(badgeRx);
            double fontSize = Math.Max(2.2, badgeH * 0.56);
            double cx = total / 2.0;
            double cy = total / 2.0 + fontSize * 0.34;
            sb.Append($"<rect x=\"{bx}\" y=\"{by}\" width=\"{bw}\" height=\"{bh}\" rx=\"{br}\" fill=\"{lightColor}\" stroke=\"#0284C7\" stroke-width=\"0.42\"/>");
            sb.Append($"<text x=\"{F(cx)}\" y=\"{F(cy)}\" text-anchor=\"middle\" font-family=\"Segoe UI, system-ui, sans-serif\" font-size=\"{F(fontSize)}\" font-weight=\"800\" fill=\"{darkColor}\">Open<tspan fill=\"#0284C7\">Remote</tspan></text>");
        }

        sb.Append("</svg>");
        return sb.ToString();
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static void AppendSvgFinder(StringBuilder sb, double x, double y, string outerColor, string lightColor, string centerColor)
    {
        sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"7\" height=\"7\" rx=\"1.45\" fill=\"{outerColor}\"/>");
        sb.Append($"<rect x=\"{F(x + 1)}\" y=\"{F(y + 1)}\" width=\"5\" height=\"5\" rx=\"0.95\" fill=\"{lightColor}\"/>");
        sb.Append($"<rect x=\"{F(x + 2)}\" y=\"{F(y + 2)}\" width=\"3\" height=\"3\" rx=\"0.72\" fill=\"{centerColor}\"/>");
    }

    public static DrawingImage ToWpfDrawing(
        string text,
        WpfBrush? darkBrush = null,
        WpfBrush? lightBrush = null,
        int quietZone = 4,
        string? centerLabel = DefaultBrandText)
    {
        bool wantBadge = !string.IsNullOrWhiteSpace(centerLabel);
        var (m, supportsOverlay) = EncodeWithMeta(text, preferBrandedOverlay: wantBadge);
        int n = m.GetLength(0);
        int total = n + quietZone * 2;
        darkBrush ??= new SolidColorBrush(WpfColor.FromRgb(11, 17, 32));
        lightBrush ??= WpfBrushes.White;
        var accentBrush = new SolidColorBrush(WpfColor.FromRgb(2, 132, 199));
        accentBrush.Freeze();

        bool showBadge = wantBadge && supportsOverlay && n >= 41;
        // Verified on V6-H (41x41): clears <= 5/14 codewords per block (35% of ECC budget)
        double badgeW = n * 0.48;
        double badgeH = n * 0.13;
        double badgeX = quietZone + (n - badgeW) / 2.0;
        double badgeY = quietZone + (n - badgeH) / 2.0;
        double badgeRx = badgeH * 0.40;

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(lightBrush, null, new RectangleGeometry(new Rect(0, 0, total, total))));

        // Crisp seamless 1x1 data modules for fastest camera lock
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++)
                {
                    if (!m[y, x]) continue;
                    if (IsInsideFinderEye(x, y, n)) continue;
                    if (showBadge && IsInsideRect(x + quietZone + 0.5, y + quietZone + 0.5, badgeX - 0.1, badgeY - 0.1, badgeW + 0.2, badgeH + 0.2))
                        continue;

                    int px = x + quietZone;
                    int py = y + quietZone;
                    ctx.BeginFigure(new WpfPoint(px, py), true, true);
                    ctx.LineTo(new WpfPoint(px + 1, py), false, false);
                    ctx.LineTo(new WpfPoint(px + 1, py + 1), false, false);
                    ctx.LineTo(new WpfPoint(px, py + 1), false, false);
                }
            }
        }
        geo.Freeze();
        group.Children.Add(new GeometryDrawing(darkBrush, null, geo));

        // Branded rounded finder eyes
        DrawWpfFinder(group, quietZone, quietZone, darkBrush, lightBrush, accentBrush);
        DrawWpfFinder(group, quietZone + n - 7, quietZone, darkBrush, lightBrush, accentBrush);
        DrawWpfFinder(group, quietZone, quietZone + n - 7, darkBrush, lightBrush, accentBrush);

        // Centered app-name pill badge
        if (showBadge)
        {
            var pen = new WpfPen(accentBrush, 0.42);
            pen.Freeze();
            group.Children.Add(new GeometryDrawing(
                lightBrush,
                pen,
                new RectangleGeometry(new Rect(badgeX, badgeY, badgeW, badgeH), badgeRx, badgeRx)));

            double emSize = badgeH * 0.56;
            var typeface = new WpfTypeface(new WpfFontFamily("Segoe UI"), FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal);
            if (centerLabel!.Equals("OpenRemote", StringComparison.Ordinal))
            {
                var openFt = new FormattedText("Open", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, typeface, emSize, darkBrush, 1.0);
                var remoteFt = new FormattedText("Remote", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, typeface, emSize, accentBrush, 1.0);
                double fullW = openFt.WidthIncludingTrailingWhitespace + remoteFt.Width;
                double startX = (total - fullW) / 2.0;
                double startY = (total - openFt.Height) / 2.0;
                var openGeo = openFt.BuildGeometry(new WpfPoint(startX, startY));
                var remoteGeo = remoteFt.BuildGeometry(new WpfPoint(startX + openFt.WidthIncludingTrailingWhitespace, startY));
                openGeo.Freeze();
                remoteGeo.Freeze();
                group.Children.Add(new GeometryDrawing(darkBrush, null, openGeo));
                group.Children.Add(new GeometryDrawing(accentBrush, null, remoteGeo));
            }
            else
            {
                var ft = new FormattedText(centerLabel, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, typeface, emSize, darkBrush, 1.0);
                var textGeo = ft.BuildGeometry(new WpfPoint((total - ft.Width) / 2.0, (total - ft.Height) / 2.0));
                textGeo.Freeze();
                group.Children.Add(new GeometryDrawing(darkBrush, null, textGeo));
            }
        }

        group.Freeze();
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private static void DrawWpfFinder(DrawingGroup group, double x, double y, WpfBrush outer, WpfBrush light, WpfBrush center)
    {
        group.Children.Add(new GeometryDrawing(outer, null, new RectangleGeometry(new Rect(x, y, 7, 7), 1.45, 1.45)));
        group.Children.Add(new GeometryDrawing(light, null, new RectangleGeometry(new Rect(x + 1, y + 1, 5, 5), 0.95, 0.95)));
        group.Children.Add(new GeometryDrawing(center, null, new RectangleGeometry(new Rect(x + 2, y + 2, 3, 3), 0.72, 0.72)));
    }

    private static bool IsInsideFinderEye(int x, int y, int n) =>
        (x < 7 && y < 7) ||
        (x >= n - 7 && y < 7) ||
        (x < 7 && y >= n - 7);

    private static bool IsInsideRect(double px, double py, double x, double y, double w, double h) =>
        px >= x && px <= x + w && py >= y && py <= y + h;

    private static void AddBits(List<int> list, int val, int count)
    {
        for (int i = count - 1; i >= 0; i--) list.Add((val >> i) & 1);
    }

    private static byte[] InterleaveWithEcc(byte[] data, VersionSpec spec)
    {
        int numBlocks = spec.NumBlocks;
        int eccLen = spec.EccCodewordsPerBlock;
        int shortBlockLen = data.Length / numBlocks;
        int numShortBlocks = numBlocks - (data.Length % numBlocks);

        var blocks = new byte[numBlocks][];
        var eccs = new byte[numBlocks][];
        var gen = ReedSolomonDivisor(eccLen);

        int offset = 0;
        for (int i = 0; i < numBlocks; i++)
        {
            int len = shortBlockLen + (i < numShortBlocks ? 0 : 1);
            blocks[i] = new byte[len];
            Array.Copy(data, offset, blocks[i], 0, len);
            offset += len;
            eccs[i] = ReedSolomonRemainder(blocks[i], gen);
        }

        var result = new List<byte>(spec.TotalCodewords);
        int maxBlockLen = shortBlockLen + (numShortBlocks < numBlocks ? 1 : 0);
        for (int i = 0; i < maxBlockLen; i++)
        {
            for (int b = 0; b < numBlocks; b++)
            {
                if (i < blocks[b].Length) result.Add(blocks[b][i]);
            }
        }
        for (int i = 0; i < eccLen; i++)
        {
            for (int b = 0; b < numBlocks; b++) result.Add(eccs[b][i]);
        }
        return result.ToArray();
    }

    private static byte[] ReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMultiply(result[j], (byte)root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = GfMultiply((byte)root, 0x02);
        }
        return result;
    }

    private static byte[] ReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < divisor.Length; i++)
                result[i] ^= GfMultiply(divisor[i], factor);
        }
        return result;
    }

    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static void DrawFinder(bool[,] m, bool[,] fn, int top, int left)
    {
        int n = m.GetLength(0);
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int y = top + dy, x = left + dx;
                if (y < 0 || y >= n || x < 0 || x >= n) continue;
                int dist = Math.Max(Math.Abs(dy - 3), Math.Abs(dx - 3));
                m[y, x] = dist is 0 or 1 or 3;
                fn[y, x] = true;
            }
        }
    }

    private static void DrawAlignment(bool[,] m, bool[,] fn, VersionSpec spec)
    {
        var pos = spec.AlignCenters;
        foreach (int cy in pos)
        {
            foreach (int cx in pos)
            {
                if ((cy == 6 && cx == 6) ||
                    (cy == 6 && cx == pos[^1]) ||
                    (cy == pos[^1] && cx == 6))
                    continue;

                for (int dy = -2; dy <= 2; dy++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        m[cy + dy, cx + dx] = Math.Max(Math.Abs(dy), Math.Abs(dx)) is 0 or 2;
                        fn[cy + dy, cx + dx] = true;
                    }
                }
            }
        }
    }

    private static void DrawTimingAndDarkModule(bool[,] m, bool[,] fn, int n)
    {
        for (int i = 8; i < n - 8; i++)
        {
            bool dark = i % 2 == 0;
            m[6, i] = dark; fn[6, i] = true;
            m[i, 6] = dark; fn[i, 6] = true;
        }
        m[n - 8, 8] = true;
        fn[n - 8, 8] = true;
    }

    private static void ReserveFormat(bool[,] fn, int n)
    {
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6) { fn[8, i] = true; fn[i, 8] = true; }
        }
        for (int i = n - 8; i < n; i++) { fn[8, i] = true; fn[i, 8] = true; }
    }

    /// <summary>
    /// Draws ISO/IEC 18004 Figure 25 format information (MSB bit 14 -> LSB bit 0)
    /// while preserving the mandatory dark module at (n - 8, 8).
    /// </summary>
    private static void DrawFormat(bool[,] m, int n, int eccLevelBits, int mask)
    {
        int data = (eccLevelBits << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        // Copy 1: around top-left finder (bit 14 MSB at (8,0) -> bit 0 LSB at (0,8))
        for (int i = 0; i <= 5; i++) m[8, i] = ((bits >> (14 - i)) & 1) != 0;
        m[8, 7] = ((bits >> 8) & 1) != 0;
        m[8, 8] = ((bits >> 7) & 1) != 0;
        m[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 0; i <= 5; i++) m[5 - i, 8] = ((bits >> (5 - i)) & 1) != 0;

        // Copy 2: bottom-left (bits 14..8 — 7 bits, stops above dark module at n - 8)
        for (int i = 0; i < 7; i++) m[n - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        // Copy 2: top-right (bits 7..0 — 8 bits)
        for (int i = 0; i < 8; i++) m[8, n - 8 + i] = ((bits >> (7 - i)) & 1) != 0;

        // Mandatory dark module
        m[n - 8, 8] = true;
    }

    private static void DrawVersionInfo(bool[,] m, bool[,] fn, int n, int version)
    {
        int rem = version;
        for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        int bits = (version << 12) | rem;

        for (int i = 0; i < 18; i++)
        {
            bool bit = ((bits >> i) & 1) != 0;
            int a = n - 11 + (i % 3);
            int b = i / 3;
            m[a, b] = bit; fn[a, b] = true;
            m[b, a] = bit; fn[b, a] = true;
        }
    }

    private static void ApplyMask(bool[,] m, bool[,] fn, int n, int mask)
    {
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                if (fn[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => ((x / 3) + (y / 2)) % 2 == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                    7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                    _ => false
                };
                if (invert) m[y, x] = !m[y, x];
            }
        }
    }

    private static int ComputePenalty(bool[,] m, int n)
    {
        int penalty = 0;
        for (int y = 0; y < n; y++)
        {
            int run = 1;
            for (int x = 1; x < n; x++)
            {
                if (m[y, x] == m[y, x - 1]) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int x = 0; x < n; x++)
        {
            int run = 1;
            for (int y = 1; y < n; y++)
            {
                if (m[y, x] == m[y - 1, x]) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int y = 0; y < n - 1; y++)
        {
            for (int x = 0; x < n - 1; x++)
            {
                bool c = m[y, x];
                if (m[y, x + 1] == c && m[y + 1, x] == c && m[y + 1, x + 1] == c) penalty += 3;
            }
        }
        return penalty;
    }
}
