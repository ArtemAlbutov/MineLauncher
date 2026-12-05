using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace MineLauncher.Core.Skins;

/// <summary>
/// Turns a Minecraft skin (64x64 or 64x32, legacy layout) into images for the launcher.
/// Legacy skins are upscaled to the modern 64x64 layout first, so one set of UVs works for both.
/// <para>
/// <see cref="RenderIsometric"/> draws the character as a pseudo-3D model (the "inventory" look). Every part is
/// a box seen from a corner: the front face, one side strip that steps back to the right and a top strip. Each
/// face is shaded differently, so the flat texture reads as a volume.
/// </para>
/// </summary>
public static partial class SkinRenderer
{
    // Front-face UV rectangles of the modern layout: (x, y, width, height).
    private static readonly Rectangle Head = new(8, 8, 8, 8);
    private static readonly Rectangle Body = new(20, 20, 8, 12);
    private static readonly Rectangle RightArm = new(44, 20, 4, 12);
    private static readonly Rectangle LeftArm = new(36, 52, 4, 12);
    private static readonly Rectangle RightLeg = new(4, 20, 4, 12);
    private static readonly Rectangle LeftLeg = new(20, 52, 4, 12);

    // Side faces (the +x face of each box). The game shows the mirrored texture on the character's left side.
    private static readonly Rectangle HeadSide = new(0, 8, 8, 8);
    private static readonly Rectangle BodySide = new(16, 20, 4, 12);
    private static readonly Rectangle RightArmSide = new(40, 20, 4, 12);
    private static readonly Rectangle LeftArmSide = new(32, 52, 4, 12);
    private static readonly Rectangle RightLegSide = new(0, 20, 4, 12);
    private static readonly Rectangle LeftLegSide = new(16, 52, 4, 12);

    // Top faces.
    private static readonly Rectangle HeadTop = new(8, 0, 8, 8);
    private static readonly Rectangle BodyTop = new(20, 16, 8, 4);
    private static readonly Rectangle RightArmTop = new(44, 16, 4, 4);
    private static readonly Rectangle LeftArmTop = new(36, 48, 4, 4);
    private static readonly Rectangle RightLegTop = new(4, 16, 4, 4);
    private static readonly Rectangle LeftLegTop = new(20, 48, 4, 4);

    /// <summary>Rectangle of the head front face in the modern layout (used by the avatar).</summary>
    public static Rectangle HeadFace => Head;

    /// <summary>Returns a 64x64 copy of the skin (legacy 64x32 skins are converted).</summary>
    public static Image<Rgba32> Normalize(byte[] png)
    {
        using var image = Image.Load<Rgba32>(png);
        return Normalize(image);
    }

    /// <summary>True when the skin is the 64x32 legacy layout (no left-side limb textures, no body layers).</summary>
    public static bool IsLegacy(byte[] png) => ReadPngSize(png) is { Height: 32 };

    /// <summary>
    /// Renders the front view. Returns PNG bytes of <paramref name="height"/> pixels tall;
    /// the width keeps the 64:144 proportion of the character.
    /// </summary>
    public static byte[] RenderFront(byte[] png, int height = 288)
    {
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height));

        var width = height / 9 * 4;

        using var source = Normalize(png);
        using var canvas = new Image<Rgba32>(width, height);

        var unit = height / 36.0;

        // x/y/w/h are in skin units; the canvas is in pixels. Without this scale the character was drawn
        // as a 16x32 pixel blob in the corner of an 80x180 canvas.
        void Blit(Rectangle uv, int x, int y, int w, int h)
            => BlitRegion(
                source,
                canvas,
                uv,
                new Rectangle(
                    (int)Math.Round(x * unit),
                    (int)Math.Round(y * unit),
                    (int)Math.Round(w * unit),
                    (int)Math.Round(h * unit)),
                unit);

        Blit(LeftArm, 0, 4, 4, 12);
        Blit(Head, 4, 0, 8, 8);
        Blit(Body, 4, 8, 8, 12);
        Blit(RightArm, 12, 4, 4, 12);
        Blit(LeftLeg, 4, 20, 4, 12);
        Blit(RightLeg, 8, 20, 4, 12);

        return EncodePng(canvas);
    }

    /// <summary>
    /// Pseudo-3D (isometric) model of the skin, <paramref name="height"/> pixels tall, PNG bytes.
    /// <para>
    /// Geometry is in skin units: the head 8×8×8, the body 8×12×4, an arm or a leg 4×12×4. Depth steps
    /// half a unit right and half a unit up (the 2:1 "inventory" skew): the model is seen slightly from the
    /// right and from above. The background is transparent — the view draws the bitmap on its own card.
    /// </para>
    /// </summary>
    public static byte[] RenderIsometric(byte[] png, int height = 600)
    {
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height));

        using var source = Normalize(png);
        var depth = IsLegacy(png) ? 3 : 4;

        // Skin units: X 0..16 (arm | body | arm), Y 0..32 (head to feet); depth leans half a unit out on each side.
        const double modelWidth = 16;
        const double modelHeight = 32;
        // The model fills exactly `height`: the top strip of the feet and the lean of the head stay inside it.
        var scale = height / modelHeight;
        var canvasWidth = (int)Math.Ceiling((modelWidth + depth) * scale);

        using var canvas = new Image<Rgba32>(canvasWidth, (int)Math.Ceiling(modelHeight * scale));
        var projection = new Projection(scale);

        // Far to near: the character's right side is behind, the left one in front. Both side strips go right
        // (that is how the inventory shows the model), so the part that is nearer is drawn over the other.
        DrawBox(source, canvas, projection, new Box(RightLeg, RightLegSide, RightLegTop) { X = 4, Y = 20, W = 4, H = 12, D = depth }, nearer: false);
        DrawBox(source, canvas, projection, new Box(RightArm, RightArmSide, RightArmTop) { X = 12, Y = 8, W = 4, H = 12, D = depth }, nearer: false);
        DrawBox(source, canvas, projection, new Box(LeftLeg, LeftLegSide, LeftLegTop) { X = 8, Y = 20, W = 4, H = 12, D = depth }, nearer: true);
        DrawBox(source, canvas, projection, new Box(Body, BodySide, BodyTop) { X = 4, Y = 8, W = 8, H = 12, D = depth }, nearer: true);
        DrawBox(source, canvas, projection, new Box(Head, HeadSide, HeadTop) { X = 4, Y = 0, W = 8, H = 8, D = 8 }, nearer: true);
        DrawBox(source, canvas, projection, new Box(LeftArm, LeftArmSide, LeftArmTop) { X = 0, Y = 8, W = 4, H = 12, D = depth }, nearer: true);

        return EncodePng(canvas);
    }

    /// <summary>Returns a square head-only PNG of <paramref name="size"/> pixels.</summary>
    public static byte[] RenderHead(byte[] png, int size = 64)
    {
        if (size <= 0)
            throw new ArgumentOutOfRangeException(nameof(size));

        using var source = Normalize(png);
        using var canvas = new Image<Rgba32>(size, size);
        BlitRegion(source, canvas, Head, new Rectangle(0, 0, size, size), size / 8.0);
        return EncodePng(canvas);
    }

    /// <summary>Returns 64x64 PNG bytes; legacy 64x32 skins are converted to the modern layout.</summary>
    public static byte[] UpgradeToModern(byte[] png)
    {
        using var modern = Normalize(png);
        return EncodePng(modern);
    }

    /// <summary>
    /// URL of the head avatar drawn by mc-heads.net (it applies the hat layer and the correct face map).
    /// Returns null when the nickname does not look like a Minecraft name.
    /// </summary>
    public static string? HeadAvatarUrl(string? nickname, int size = 64)
    {
        if (string.IsNullOrWhiteSpace(nickname) || !NicknameRegex().IsMatch(nickname))
            return null;

        return $"https://mc-heads.net/avatar/{Uri.EscapeDataString(nickname)}/{Math.Clamp(size, 16, 512)}";
    }

    /// <summary>Skin units → pixels: x and y straight, a unit of depth half a unit right and half a unit up.</summary>
    private readonly struct Projection
    {
        private readonly double _scale;

        public Projection(double scale) => _scale = scale;

        public (double X, double Y) Map(double x, double y) => (x * _scale, y * _scale);

        /// <summary>Screen vector of the given amount of depth.</summary>
        public (double X, double Y) Depth(double amount) => (amount / 2.0 * _scale, -amount / 2.0 * _scale);
    }

    /// <summary>A body part: placement, size and the texture rectangles of its three visible faces.</summary>
    private readonly record struct Box(Rectangle Front, Rectangle Side, Rectangle Top)
    {
        public double X { get; init; }

        public double Y { get; init; }

        public double W { get; init; }

        public double H { get; init; }

        public double D { get; init; }
    }

    /// <summary>
    /// Draws one box: the front face (width × height), a side strip one depth wide that steps back to the
    /// right of the front's right edge (the visible flank in the inventory view), and a top strip one depth
    /// tall above it. Each face is a parallelogram, so the texture columns keep their slant and the model stays
    /// a crisp Minecraft picture at any size.
    /// </summary>
    private static void DrawBox(Image<Rgba32> source, Image<Rgba32> canvas, Projection projection, Box box, bool nearer)
    {
        var (ax, ay) = projection.Map(box.X, box.Y);
        var (bx, by) = projection.Map(box.X + box.W, box.Y);
        var (cx, cy) = projection.Map(box.X + box.W, box.Y + box.H);
        var (dx, dy) = projection.Map(box.X, box.Y + box.H);
        var (sx, sy) = projection.Depth(box.D);

        // Side face: the right edge of the front, pushed back by the depth. The game mirrors the texture for the
        // character's left side (the arm and the leg on screen-right).
        if (nearer)
            FillFace(canvas, source, box.Side, (bx + sx, by + sy), (bx, by), (cx, cy), (cx + sx, cy + sy), shade: 0.68, mirror: true);
        else
            FillFace(canvas, source, box.Side, (bx, by), (bx + sx, by + sy), (cx + sx, cy + sy), (cx, cy), shade: 0.68, mirror: false);

        // Top: the front's top edge pushed back.
        FillFace(canvas, source, box.Top, (ax, ay), (bx, by), (bx + sx, by + sy), (ax + sx, ay + sy), shade: 1.1, mirror: false);

        // Front, last: it must cover the seam of the two strips.
        FillFace(canvas, source, box.Front, (ax, ay), (bx, by), (cx, cy), (dx, dy), shade: 1.0, mirror: false);
    }

    /// <summary>
    /// Paints one parallelogram of the canvas from a texture rectangle. <paramref name="a"/> is the texture's
    /// top-left corner, <paramref name="b"/> the end of its top row, <paramref name="d"/> the end of its left
    /// column. Sampling is nearest-neighbour, which keeps the pixels square and sharp.
    /// </summary>
    private static void FillFace(
        Image<Rgba32> canvas,
        Image<Rgba32> source,
        Rectangle uv,
        (double X, double Y) a,
        (double X, double Y) b,
        (double X, double Y) c,
        (double X, double Y) d,
        double shade,
        bool mirror)
    {
        var minX = Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X));
        var maxX = Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X));
        var minY = Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y));
        var maxY = Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y));

        var x0 = Math.Max(0, (int)Math.Floor(minX));
        var y0 = Math.Max(0, (int)Math.Floor(minY));
        var x1 = Math.Min(canvas.Width - 1, (int)Math.Ceiling(maxX));
        var y1 = Math.Min(canvas.Height - 1, (int)Math.Ceiling(maxY));

        // Edges: e1 = a→b (texture x), e2 = a→d (texture y).
        var e1x = b.X - a.X;
        var e1y = b.Y - a.Y;
        var e2x = d.X - a.X;
        var e2y = d.Y - a.Y;
        var det = e1x * e2y - e1y * e2x;
        if (Math.Abs(det) < 1e-9)
            return;

        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var px = x + 0.5 - a.X;
                var py = y + 0.5 - a.Y;

                var u = (px * e2y - py * e2x) / det;
                var v = (e1x * py - e1y * px) / det;
                if (u < 0 || v < 0 || u >= 1 || v >= 1)
                    continue;

                if (mirror)
                    u = 1 - u;

                var fx = Math.Clamp((int)(u * uv.Width), 0, uv.Width - 1);
                var fy = Math.Clamp((int)(v * uv.Height), 0, uv.Height - 1);
                var color = source[uv.X + fx, uv.Y + fy];
                if (color.A == 0)
                    continue;

                canvas[x, y] = Shade(color, shade);
            }
        }
    }

    private static Rgba32 Shade(Rgba32 color, double shade)
    {
        if (Math.Abs(shade - 1.0) < 1e-6)
            return color;

        static byte Scale(byte value, double factor)
            => (byte)Math.Clamp(value * factor, 0, 255);

        return new Rgba32(Scale(color.R, shade), Scale(color.G, shade), Scale(color.B, shade), color.A);
    }

    private static byte[] EncodePng(Image<Rgba32> image)
    {
        using var buffer = new MemoryStream();
        image.SaveAsPng(buffer);
        return buffer.ToArray();
    }

    /// <summary>Nearest-neighbour copy of an 8x8-based pixel region; keeps the Minecraft look crisp.</summary>
    private static void BlitRegion(
        Image<Rgba32> source,
        Image<Rgba32> canvas,
        Rectangle uv,
        Rectangle target,
        double scale)
    {
        for (var ty = 0; ty < target.Height; ty++)
        {
            for (var tx = 0; tx < target.Width; tx++)
            {
                var sx = uv.X + (int)Math.Min(uv.Width - 1, tx / scale);
                var sy = uv.Y + (int)Math.Min(uv.Height - 1, ty / scale);
                canvas[target.X + tx, target.Y + ty] = source[sx, sy];
            }
        }
    }

    /// <summary>Legacy skins (64x32) have no left arm/leg; mirror the right limbs into the modern slots.</summary>
    private static Image<Rgba32> Normalize(Image<Rgba32> image)
    {
        if (image.Width != 64 || (image.Height != 32 && image.Height != 64))
            throw new InvalidDataException($"Неподдерживаемый размер скина {image.Width}?{image.Height}");

        if (image.Height == 64)
            return image.Clone();

        var modern = new Image<Rgba32>(64, 64);
        modern.Mutate(ctx => ctx.DrawImage(image, new Point(0, 0), 1f));

        // Legacy has only the right limb block (16x16): top, bottom and all four sides. Copy the whole block
        // into the modern left-limb slot, not just the 4x4 top face, otherwise the left arm and leg stay
        // transparent except for a tiny cap.
        Copy(image, modern, new Rectangle(0, 16, 16, 16), new Point(16, 48));   // right leg block -> left leg
        Copy(image, modern, new Rectangle(40, 16, 16, 16), new Point(32, 48));  // right arm block -> left arm

        // The caller owns the loaded image: Normalize(byte[]) disposes it after either branch.
        return modern;
    }

    private static void Copy(Image<Rgba32> source, Image<Rgba32> target, Rectangle area, Point destination)
    {
        for (var y = 0; y < area.Height; y++)
        {
            for (var x = 0; x < area.Width; x++)
                target[destination.X + x, destination.Y + y] = source[area.X + x, area.Y + y];
        }
    }

    /// <summary>Reads the PNG header only: a legacy 64x32 skin has no depth data.</summary>
    private static (int Width, int Height)? ReadPngSize(byte[] png)
    {
        if (png.Length < 24)
            return null;

        var width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        var height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return width == 64 && height is 32 or 64 ? (width, height) : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,16}$")]
    private static partial Regex NicknameRegex();
}
