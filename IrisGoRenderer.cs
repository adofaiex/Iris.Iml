using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.UI;
using SD = System.Drawing;

namespace Iris.Iml
{
    /// <summary>
    /// UGUI (GameObject) backend for IML. Feature-parity with
    /// <see cref="IrisGuiRenderer"/>: every element, attribute and style setter the
    /// IMGUI backend understands is rendered here as real UGUI objects, so the whole
    /// settings UI can move off IMGUI (which is far too slow) without touching IML.
    /// </summary>
    public class IrisGoRenderer : IImlRenderer
    {
        private readonly ImlParser _parser = new();
        private ImlDocument _document;
        private IBindingContext _dataContext;
        private ExpressionEvaluator _evaluator;
        private readonly Dictionary<string, Action> _handlers = new();
        private readonly Dictionary<string, Action<object>> _genericHandlers = new();
        private readonly Dictionary<string, Action<Rect, RendererInternal.DrawArgs>> _drawHandlers = new();
        private readonly Dictionary<string, Texture2D> _textureCache = new();
        private readonly Dictionary<string, ImlStyle> _styleCache = new();
        private readonly List<ImlStyle> _selectorStyles = new();
        private readonly Dictionary<string, Func<object[], object>> _registeredFunctions = new();
        private readonly HashSet<string> _parsedRefs = new();
        private readonly Dictionary<string, ImlDocument> _referenceCache = new();

        /// <summary>Documents currently being built, innermost last. ForEach resolves
        /// templates against the document the loop actually lives in.</summary>
        private readonly List<ImlDocument> _docStack = new();

        /// <summary>
        /// ForEach variable scopes active during the build pass. UGUI click/change
        /// listeners fire long after the build, when the loop variable is gone, so a
        /// handler like <c>on-click="OnLanguageClick(item.key)"</c> would evaluate
        /// against a null <c>item</c> (IMGUI did not have this problem: it evaluated
        /// during the render pass, while the loop was still active).
        /// </summary>
        private readonly List<Dictionary<string, object>> _loopScopes = new();

        /// <summary>For each row (HBox) built this pass: does it contain a &lt;Fill/&gt;?</summary>
        private readonly Dictionary<Transform, bool> _rowsWithFill = new();

        private IIrrLayout _layout;
        private GameObject _rootObject;
        private bool _dirty = true;
        private Font _defaultFont;

        private bool _hotReloadEnabled;
        private FileSystemWatcher _fileWatcher;
        private float _lastReloadTime;
        private const float ReloadCooldown = 0.5f;

        public string CurrentFilePath { get; private set; }
        public Action<string> LogDelegate { get; set; }

        /// <summary>Set the root transform to parent UI under (e.g. a Canvas).</summary>
        public GameObject RootObject { get => _rootObject; set => _rootObject = value; }

        /// <summary>Optional parent transform for the root Canvas. If set, Canvas will be parented here.</summary>
        public Transform ParentTransform { get; set; }

        /// <summary>
        /// Raised after any registered handler ran. Hosts that re-render on demand
        /// (instead of every frame, like the IMGUI backend) use it to flag the tree
        /// stale: a click that flips a Switch also changes bound expressions elsewhere.
        /// </summary>
        public Action? OnHandlerInvoked { get; set; }

        /// <summary>Master switch: hides/shows the whole tree without destroying it.</summary>
        public bool Visible
        {
            get => _rootObject != null && _rootObject.activeSelf;
            set { if (_rootObject != null) _rootObject.SetActive(value); }
        }

        public void SetLayout(IIrrLayout layout) => _layout = layout;

        // ---- Sprite cache ----
        // UGUI Image requires a non-null sprite to render. AddComponent<Image>() defaults
        // sprite to null, which is why the dialog/button/icon backgrounds all came out
        // invisible. We cache a flat 1x1 white sprite (for solid color panels), a
        // procedurally generated rounded-corner sprite per radius (for 9-slice corners)
        // and sprites wrapping the shared GuiTextureFactory output (switch pill,
        // checkbox, arrows, checkmark) so both backends draw identical pixels.
        private static Sprite _flatSprite;
        private static readonly Dictionary<int, Sprite> _roundedSpriteCache = new();
        private static readonly Dictionary<string, Sprite> _iconSpriteCache = new();
        private static readonly Dictionary<string, Sprite> _textureSpriteCache = new();
        private static readonly Dictionary<string, Sprite> _checkmarkSpriteCache = new();

        /// <summary>Sibling gap between rows (ImlTheme.Spacing).</summary>
        private static int SiblingSpacing => ImlTheme.Spacing;

        private static Sprite FlatSprite
        {
            get
            {
                if (_flatSprite != null) return _flatSprite;
                var tex = Texture2D.whiteTexture;
                _flatSprite = Sprite.Create(
                    tex,
                    new Rect(0, 0, tex.width, tex.height),
                    new Vector2(0.5f, 0.5f),
                    100f, 0, SpriteMeshType.FullRect);
                _flatSprite.name = "IrisFlat";
                _flatSprite.hideFlags = HideFlags.HideAndDontSave;
                return _flatSprite;
            }
        }

        /// <summary>Rounded 9-sliced white sprite (tint via Image.color). For host window chrome.</summary>
        public static Sprite RoundedSprite(int radius) => GetRoundedSprite(radius);


        private static Sprite GetRoundedSprite(int radius)
        {
            if (radius <= 0) return FlatSprite;
            if (_roundedSpriteCache.TryGetValue(radius, out var cached)) return cached;

            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = $"IrisRounded_{radius}",
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear,
            };

            var pixels = new Color32[size * size];
            float r = radius;
            float r2 = r * r;
            float innerR2 = (r - 1.5f) * (r - 1.5f);

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int dx = 0, dy = 0;
                    if (x < radius) dx = radius - x;
                    else if (x >= size - radius) dx = x - (size - radius - 1);
                    if (y < radius) dy = radius - y;
                    else if (y >= size - radius) dy = y - (size - radius - 1);

                    float distSq = (float)(dx * dx + dy * dy);
                    byte alpha;
                    if (distSq <= innerR2)
                    {
                        alpha = 255;
                    }
                    else if (distSq < r2)
                    {
                        float dist = Mathf.Sqrt(distSq);
                        alpha = (byte)Mathf.Clamp((r - dist + 0.5f) * 255f, 0f, 255f);
                    }
                    else
                    {
                        alpha = 0;
                    }

                    pixels[y * size + x] = new Color32(255, 255, 255, alpha);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);

            // 9-slice with border = radius so corners keep their shape at any size.
            var border = new Vector4(radius, radius, radius, radius);
            var sprite = Sprite.Create(
                tex,
                new Rect(0, 0, size, size),
                new Vector2(0.5f, 0.5f),
                100f, 0, SpriteMeshType.FullRect,
                border);
            sprite.name = $"IrisRounded_{radius}";
            sprite.hideFlags = HideFlags.HideAndDontSave;
            _roundedSpriteCache[radius] = sprite;
            return sprite;
        }

        /// <summary>Wrap a texture from <see cref="GuiTextureFactory"/> in a 9-sliced sprite.</summary>
        private static Sprite ToSprite(Texture2D tex, int sliceBorder, string name)
        {
            if (tex == null) return FlatSprite;
            var key = $"{name}_{tex.GetInstanceID()}_{sliceBorder}";
            if (_textureSpriteCache.TryGetValue(key, out var cached)) return cached;

            var border = new Vector4(sliceBorder, sliceBorder, sliceBorder, sliceBorder);
            var sprite = Sprite.Create(
                tex,
                new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f, 0, SpriteMeshType.FullRect,
                border);
            sprite.name = name;
            sprite.hideFlags = HideFlags.HideAndDontSave;
            _textureSpriteCache[key] = sprite;
            return sprite;
        }


        /// <summary>
        /// Tick mark for the UGUI checkbox. GuiTextureFactory draws it in IMGUI's
        /// top-down texture space (GUI.DrawTexture samples v = 0 at the top), whereas
        /// Sprite/Image sample bottom-up �?reusing that texture as a sprite renders the
        /// tick upside down ("�? instead of "�?). Flip a private copy for UGUI.
        /// (The arrow glyph is already orientation-corrected inside the factory.)
        /// </summary>
        private static Sprite CheckmarkSprite(int size, Color color)
        {
            var key = size + "|" + color.ToHex();
            if (_checkmarkSpriteCache.TryGetValue(key, out var cached)) return cached;

            var source = GuiTextureFactory.GetCheckmark(size, color);
            var tex = FlipVertical(source);
            tex.name = $"IrisCheckmark_{size}_{color.ToHex()}";
            tex.hideFlags = HideFlags.HideAndDontSave;

            var sprite = Sprite.Create(
                tex,
                new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f, 0, SpriteMeshType.FullRect);
            sprite.name = tex.name;
            sprite.hideFlags = HideFlags.HideAndDontSave;
            _checkmarkSpriteCache[key] = sprite;
            return sprite;
        }

        private static Texture2D FlipVertical(Texture2D source)
        {
            int width = source.width;
            int height = source.height;
            var pixels = source.GetPixels();
            var flipped = new Color[pixels.Length];
            for (int y = 0; y < height; y++)
                Array.Copy(pixels, (height - 1 - y) * width, flipped, y * width, width);

            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
            tex.SetPixels(flipped);
            tex.Apply(false, true);
            return tex;
        }

        // ---- Icon rendering ----
        // Icons are rasterized with the exact same System.Drawing pipeline that
        // IridiumLayout uses (see v2/UI/IridiumLayout.cs RenderCircleGlyph + Draw*):
        // an anti-aliased colored disc with a darker border ring and a white vector
        // symbol, rows flipped to match Unity's texture orientation. This keeps the
        // icons pixel-identical and correctly oriented instead of the old flat disc
        // with an Arial font glyph on top.
        private static Sprite GetIconSprite(string style)
        {
            if (_iconSpriteCache.TryGetValue(style, out var cached)) return cached;

            // Palette from IridiumLayout's Resolution icon set.
            (Color fill, Color border) = style switch
            {
                "information" => (new Color(0x49 / 255f, 0x4F / 255f, 0x5C / 255f), new Color(0x37 / 255f, 0x39 / 255f, 0x3F / 255f)),
                "success"     => (new Color(0x03 / 255f, 0x98 / 255f, 0x55 / 255f), new Color(0x02 / 255f, 0x79 / 255f, 0x48 / 255f)),
                "warning"     => (new Color(0xF7 / 255f, 0x90 / 255f, 0x09 / 255f), new Color(0xDC / 255f, 0x68 / 255f, 0x03 / 255f)),
                "error"       => (new Color(0xD9 / 255f, 0x20 / 255f, 0x20 / 255f), new Color(0xB4 / 255f, 0x18 / 255f, 0x18 / 255f)),
                "stop"        => (new Color(0xD9 / 255f, 0x20 / 255f, 0x20 / 255f), new Color(0xB4 / 255f, 0x18 / 255f, 0x18 / 255f)),
                _             => (new Color(0x49 / 255f, 0x4F / 255f, 0x5C / 255f), new Color(0x37 / 255f, 0x39 / 255f, 0x3F / 255f)),
            };
            var stroke = new Color(0xF8 / 255f, 0xF9 / 255f, 0xFA / 255f); // IridiumLayout TitleTextColors

            // Render at 2x the layout size (24px) for crisp downscaling by the UI.
            const int size = 48;
            var texture = RenderIconTexture(size, size, graphics =>
                RenderCircleGlyph(graphics, size, fill, border, stroke, style));
            texture.name = $"IrisIcon_{style}";
            texture.hideFlags = HideFlags.HideAndDontSave;
            texture.filterMode = FilterMode.Bilinear;
            texture.wrapMode = TextureWrapMode.Clamp;

            var sprite = Sprite.Create(
                texture,
                new Rect(0, 0, size, size),
                new Vector2(0.5f, 0.5f),
                100f, 0, SpriteMeshType.FullRect);
            sprite.name = $"IrisIcon_{style}";
            sprite.hideFlags = HideFlags.HideAndDontSave;
            _iconSpriteCache[style] = sprite;
            return sprite;
        }

        private static void RenderCircleGlyph(
            SD.Graphics graphics,
            int size,
            Color color,
            Color borderColor,
            Color strokeColor,
            string style
        )
        {
            var border = size * 2 / 20F;
            {
                using var path = new GraphicsPath();
                path.AddArc(0, 0, size, size, 0, 360);
                path.CloseFigure();
                using var brush = new SD.SolidBrush(DrawingColor(borderColor));
                graphics.FillPath(brush, path);
            }
            {
                using var path = new GraphicsPath();
                path.AddArc(border, border, size - border - border, size - border - border, 0, 360);
                path.CloseFigure();
                using var brush = new SD.SolidBrush(DrawingColor(color));
                graphics.FillPath(brush, path);
            }

            switch (style)
            {
                case "information": DrawInformation(graphics, size, strokeColor); break;
                case "success": DrawSuccess(graphics, size, strokeColor); break;
                case "warning": DrawWarning(graphics, size, strokeColor); break;
                case "error": DrawError(graphics, size, strokeColor); break;
                case "stop": DrawStop(graphics, size, strokeColor); break;
            }
        }

        private static Texture2D RenderIconTexture(int width, int height, Action<SD.Graphics> renderer)
        {
            Color[] pixels;
            var stride = width * 4;

            byte[] rawBytes;
            {
                using var bitmap = new SD.Bitmap(width, height, PixelFormat.Format32bppArgb);
                using var graphics = SD.Graphics.FromImage(bitmap);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.Clear(SD.Color.Transparent);
                renderer(graphics);
                var rect = new SD.Rectangle(0, 0, width, height);
                var bitmapData = bitmap.LockBits(rect, ImageLockMode.ReadOnly, bitmap.PixelFormat);
                rawBytes = new byte[Math.Abs(bitmapData.Stride) * bitmap.Height];
                Marshal.Copy(bitmapData.Scan0, rawBytes, 0, rawBytes.Length);
                bitmap.UnlockBits(bitmapData);
                stride = Math.Abs(bitmapData.Stride);
            }

            pixels = new Color[width * height];
            for (var row = 0; row < height; row++)
            {
                // Flip rows so the texture's top row maps to Unity's top (y = height).
                var sourceRow = (height - 1 - row) * stride;
                for (var col = 0; col < width; col++)
                {
                    var source = sourceRow + col * 4;
                    pixels[row * width + col] = new Color(
                        rawBytes[source + 2] / 255F,
                        rawBytes[source + 1] / 255F,
                        rawBytes[source] / 255F,
                        rawBytes[source + 3] / 255F
                    );
                }
            }

            var texture = new Texture2D(width, height, TextureFormat.ARGB32, false);
            texture.SetPixels(pixels);
            texture.Apply(false, true);
            return texture;
        }

        private static SD.Color DrawingColor(Color color)
        {
            return SD.Color.FromArgb(
                (int)(color.a * 255),
                (int)(color.r * 255),
                (int)(color.g * 255),
                (int)(color.b * 255)
            );
        }

        private static SD.Pen StrokePen(int size, Color strokeColor, float thickness)
        {
            var pen = new SD.Pen(DrawingColor(strokeColor), size * thickness / 20F);
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            return pen;
        }

        private static void FillDot(SD.Graphics graphics, float x, float y, float diameter, Color strokeColor)
        {
            using var path = new GraphicsPath();
            path.AddArc(x, y, diameter, diameter, 0, 360);
            path.CloseFigure();
            using var brush = new SD.SolidBrush(DrawingColor(strokeColor));
            graphics.FillPath(brush, path);
        }

        private static void DrawRingWithStem(SD.Graphics graphics, int size, Color strokeColor, float stemTop, float stemBottom)
        {
            using var path = new GraphicsPath();
            path.AddArc(size * 4 / 20F, size * 4 / 20F, size * 12 / 20F, size * 12 / 20F, 0, 360);
            path.StartFigure();
            path.AddLine(size * 10 / 20F, size * stemTop / 20F, size * 10 / 20F, size * stemBottom / 20F);
            using var pen = StrokePen(size, strokeColor, 1.5F);
            graphics.DrawPath(pen, path);
        }

        private static void DrawInformation(SD.Graphics graphics, int size, Color strokeColor)
        {
            DrawRingWithStem(graphics, size, strokeColor, 9.5F, 13F);
            FillDot(graphics, size * 9.25F / 20F, size * 6.25F / 20F, size * 1.5F / 20F, strokeColor);
        }

        private static void DrawSuccess(SD.Graphics graphics, int size, Color strokeColor)
        {
            using var path = new GraphicsPath();
            path.AddArc(size * 4 / 20F, size * 4 / 20F, size * 12 / 20F, size * 12 / 20F, 0, 285);
            path.StartFigure();
            path.AddLines([
                new SD.PointF(size * 8 / 20F, size * 9F / 20F),
                new SD.PointF(size * 10 / 20F, size * 11F / 20F),
                new SD.PointF(size * 16 / 20F, size * 5F / 20F)
            ]);
            using var pen = StrokePen(size, strokeColor, 1.5F);
            graphics.DrawPath(pen, path);
        }

        private static void DrawWarning(SD.Graphics graphics, int size, Color strokeColor)
        {
            using var path = new GraphicsPath();
            AppendRoundedPolyline(
                path,
                size * 2 / 20F,
                true,
                PolarPoint(size, 30, 9),
                PolarPoint(size, 150, 9),
                PolarPoint(size, 270, 9)
            );
            path.CloseFigure();
            path.AddLine(size * 10 / 20F, size * 7 / 20F, size * 10 / 20F, size * 10.5F / 20F);
            using var pen = StrokePen(size, strokeColor, 1.5F);
            graphics.DrawPath(pen, path);

            FillDot(graphics, size * 9.25F / 20F, size * 12.25F / 20F, size * 1.5F / 20F, strokeColor);
        }

        private static void DrawError(SD.Graphics graphics, int size, Color strokeColor)
        {
            DrawRingWithStem(graphics, size, strokeColor, 7F, 10.5F);
            FillDot(graphics, size * 9.25F / 20F, size * 12.25F / 20F, size * 1.5F / 20F, strokeColor);
        }

        private static SD.PointF PolarPoint(int size, double angleDegrees, double distance)
        {
            return new SD.PointF(
                (float)(size * (10 + distance * Math.Cos(angleDegrees / 180 * Math.PI)) / 20),
                (float)(size * (11 + distance * Math.Sin(angleDegrees / 180 * Math.PI)) / 20)
            );
        }

        private static void DrawStop(SD.Graphics graphics, int size, Color strokeColor)
        {
            using var path = new GraphicsPath();
            var inset = size * 4.5F / 20F;
            var block = size * 11F / 20F;
            path.AddRectangle(new SD.RectangleF(inset, inset, block, block));
            using var brush = new SD.SolidBrush(DrawingColor(strokeColor));
            graphics.FillPath(brush, path);
        }

        private static void AppendRoundedPolyline(
            GraphicsPath path,
            double radius,
            bool close,
            params SD.PointF[] points
        )
        {
            var count = points.Length;

            if (count <= 1) return;

            if (count == 2)
            {
                path.AddLine(points[0], points[1]);
                return;
            }

            radius = Math.Max(radius, 0);

            List<double> segmentLengths = [];

            for (var i = 0; i < count; i++)
            {
                var from = points[i];
                var to = points[i + 1 == count ? 0 : i + 1];
                var dx = to.X - from.X;
                var dy = to.Y - from.Y;
                segmentLengths.Add(Math.Sqrt(dx * dx + dy * dy));
            }

            List<double> cornerRadii = [];

            for (var i = 1; i < count - 1; i++)
                cornerRadii.Add(Math.Min(radius, Math.Min(segmentLengths[i - 1] / 2, segmentLengths[i] / 2)));

            if (close)
            {
                cornerRadii.Add(Math.Min(radius, Math.Min(segmentLengths[count - 2] / 2, segmentLengths[count - 1] / 2)));
                cornerRadii.Add(Math.Min(radius, Math.Min(segmentLengths[count - 1] / 2, segmentLengths[0] / 2)));
            }
            else
            {
                cornerRadii[0] = Math.Min(radius, Math.Min(segmentLengths[0], segmentLengths[1] / 2));
                cornerRadii[cornerRadii.Count - 1] = Math.Min(
                    radius,
                    Math.Min(segmentLengths[count - 3] / 2, segmentLengths[count - 2])
                );
                var leadLength = segmentLengths[0] - CornerProjection(
                    cornerRadii[0],
                    points[0].X,
                    points[0].Y,
                    points[1].X,
                    points[1].Y,
                    points[2].X,
                    points[2].Y
                );
                var leadX = (points[1].X - points[0].X) * leadLength / segmentLengths[0];
                var leadY = (points[1].Y - points[0].Y) * leadLength / segmentLengths[0];
                path.AddLine(points[0], points[0] + new SD.SizeF((float)leadX, (float)leadY));
            }

            for (var i = 0; i < cornerRadii.Count; i++)
            {
                var cornerRadius = cornerRadii[i];
                var p1 = points[i];
                var p2 = points[i + 1 >= count ? i + 1 - count : i + 1];
                var p3 = points[i + 2 >= count ? i + 2 - count : i + 2];
                AppendCornerArc(path, cornerRadius, p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y);
            }

            if (close) path.CloseFigure();
            else path.AddLine(path.GetLastPoint(), points[count - 1]);
        }

        private static void AppendCornerArc(
            GraphicsPath path,
            double radius,
            double xA,
            double yA,
            double xC,
            double yC,
            double xB,
            double yB
        )
        {
            var dx1 = xA - xC;
            var dy1 = yA - yC;
            var dx2 = xB - xC;
            var dy2 = yB - yC;
            var len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
            var len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
            dx1 /= len1;
            dy1 /= len1;
            dx2 /= len2;
            dy2 /= len2;
            var dot = dx1 * dx2 + dy1 * dy2;
            var startAngle = (Math.Atan2(dy1, dx1) * 180 / Math.PI % 360 + 360) % 360;
            var endAngle = (Math.Atan2(dy2, dx2) * 180 / Math.PI % 360 + 360) % 360;
            if (startAngle > endAngle) (startAngle, endAngle) = (endAngle, startAngle);
            if (endAngle - startAngle > 180) (startAngle, endAngle) = (endAngle, startAngle + 360);

            var scale = radius / Math.Sqrt(1 - dot * dot);
            var centerX = xC + (dx1 + dx2) * scale;
            var centerY = yC + (dy1 + dy2) * scale;

            path.AddArc(
                (float)(centerX - radius),
                (float)(centerY - radius),
                (float)(radius + radius),
                (float)(radius + radius),
                (float)(endAngle + 90),
                (float)(startAngle - endAngle + 180)
            );
        }

        private static double CornerProjection(
            double radius,
            double xA,
            double yA,
            double xC,
            double yC,
            double xB,
            double yB
        )
        {
            var dx1 = xA - xC;
            var dy1 = yA - yC;
            var dx2 = xB - xC;
            var dy2 = yB - yC;
            var len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
            var len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
            dx1 /= len1;
            dy1 /= len1;
            dx2 /= len2;
            dy2 /= len2;
            var dot = dx1 * dx2 + dy1 * dy2;
            var sx = dx1 + dx2;
            var sy = dy1 + dy2;
            return radius * Math.Sqrt((sx * sx + sy * sy) / (2 - dot - dot));
        }

        // ========== Style helpers ==========

        /// <summary>Apply background color, border and corner radius to a freshly created Image.</summary>
        private void ApplyBackgroundStyle(Image img, ImlStyle style, bool raycastTarget = false)
        {
            img.raycastTarget = raycastTarget;
            // Decorative background: its size comes from the RectTransform / LayoutElement,
            // never from the sprite. Image is an ILayoutElement that reports the sprite
            // size (64px for our rounded sprites), which would otherwise be max'd into
            // whatever container measures this object and inflate its height.
            img.useGUILayout = false;
            if (style?.Setters == null)
            {
                img.sprite = FlatSprite;
                return;
            }

            var hasBg = StyleColor(style, "background", out var bgColor);
            if (hasBg) img.color = bgColor;

            var radius = Mathf.Max(StyleInt(style, "radius"), 0);
            var borderWidth = Mathf.Max(StyleInt(style, "borderWidth"), 0);
            var hasBorderColor = StyleColor(style, "borderColor", out var borderColor);
            var hasBorder = borderWidth > 0 && hasBorderColor;
            if (!hasBorder) borderColor = Color.clear;

            if (hasBorder)
            {
                // Bake fill + border into one 9-sliced texture so the border follows the
                // corner radius (a tinted white sprite cannot draw an outline).
                int texSize = Mathf.Max(2 * radius + 2, 16);
                var tex = GuiTextureFactory.GetRoundedRect(
                    texSize, texSize, radius,
                    hasBg ? bgColor : Color.white,
                    borderColor,
                    borderWidth);
                img.sprite = ToSprite(tex, radius, $"IrisBg_{tex.GetInstanceID()}");
                img.type = Image.Type.Sliced;
                return;
            }

            if (radius > 0)
            {
                img.sprite = GetRoundedSprite(radius);
                img.type = Image.Type.Sliced;
            }
            else
            {
                img.sprite = FlatSprite;
                img.type = Image.Type.Simple;
            }
        }

        private static string StyleString(ImlStyle style, string key, string fallback = "")
        {
            if (style?.Setters != null && style.Setters.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v))
                return v;
            return fallback;
        }

        private float _uiScale = 1f;

        /// <summary>True while a text field owns the keyboard focus.</summary>
        private bool IsTextInputFocused()
        {
            var eventSystem = UnityEngine.EventSystems.EventSystem.current;
            if (eventSystem == null) return false;
            var selected = eventSystem.currentSelectedGameObject;
            if (selected == null) return false;
            return selected.GetComponent<InputField>() != null;
        }

        /// <summary>
        /// Structural fingerprint of the document: tags, resolved conditions and ForEach
        /// item counts. While this is unchanged the GameObjects can stay exactly as they
        /// are — UGUI is retained-mode, so rebuilding identical content only destroys
        /// focus, caret, hover and scroll state.
        /// </summary>
        private string ComputeStructureHash()
        {
            if (_document?.Root == null || _evaluator == null) return "";
            var sb = new System.Text.StringBuilder(1024);
            AppendStructureHash(_document.Root, sb, 0);
            return sb.ToString();
        }

        private void AppendStructureHash(ImlElement element, System.Text.StringBuilder sb, int depth)
        {
            if (element == null || depth > 64) return;

            sb.Append(element.TagName).Append('(');

            if (element.TagName == "If")
            {
                var cond = element.GetExpression("condition");
                bool visible = string.IsNullOrEmpty(cond) || _evaluator.EvaluateBoolean(cond);
                sb.Append(visible ? '1' : '0');
                if (!visible) { sb.Append(");"); return; }
            }
            if (element.HasAttribute("visible"))
            {
                var vis = element.GetExpression("visible");
                bool visible = string.IsNullOrEmpty(vis) || _evaluator.EvaluateBoolean(vis);
                sb.Append(visible ? 'v' : 'x');
                if (!visible) { sb.Append(");"); return; }
            }

            var tag = element.TagName;
            // class/style participate: they decide the styling (active tab highlight,
            // element vs primary button) and must trigger a re-render when they change.
            try
            {
                sb.Append('|').Append(ResolveAttributeValue(element, "class"));
                sb.Append('|').Append(ResolveAttributeValue(element, "style"));
            }
            catch { }

            if (tag == "ForEach")
            {
                var itemsExpr = element.GetExpression("items");
                int count = 0;
                try
                {
                    if (!string.IsNullOrEmpty(itemsExpr) && _evaluator.Evaluate(itemsExpr) is IEnumerable items)
                    {
                        foreach (var item in items)
                        {
                            count++;
                            // Identity matters: same count with different rows must rebuild.
                            sb.Append('~').Append(item?.ToString());
                        }
                    }
                }
                catch { }
                sb.Append('#').Append(count);
            }

            sb.Append(':');
            foreach (var child in element.Children)
                if (child is ImlElement ce)
                    AppendStructureHash(ce, sb, depth + 1);

            sb.Append(");");
        }
        /// <summary>
        /// Multiplier for every themed metric (font sizes, control sizes, paddings).
        /// The panel is sized in canvas units, so without this the content keeps its
        /// reference-resolution size and looks tiny inside a large window.
        /// </summary>
        public float UiScale
        {
            get => _uiScale;
            set => _uiScale = Mathf.Clamp(value, 0.5f, 3f);
        }

        /// <summary>Properties that are ratios/flags and must never be scaled.</summary>
        private static bool IsUnscaledProperty(string key)
            => key == "flexGrow" || key == "opacity" || key == "gap";

        private float S(float value) => value * _uiScale;
        private int S(int value) => Mathf.RoundToInt(value * _uiScale);

        private int StyleInt(ImlStyle style, string key, int fallback = 0)
        {
            int raw = style?.Setters != null && style.Setters.TryGetValue(key, out var v) && int.TryParse(v, out var n)
                ? n
                : fallback;
            return IsUnscaledProperty(key) ? raw : S(raw);
        }

        private float StyleFloat(ImlStyle style, string key, float fallback = 0f)
        {
            float raw = style?.Setters != null && style.Setters.TryGetValue(key, out var v) && float.TryParse(v, out var n)
                ? n
                : fallback;
            return IsUnscaledProperty(key) ? raw : S(raw);
        }

        private static bool StyleColor(ImlStyle style, string key, out Color color)
        {
            color = Color.white;
            if (style?.Setters == null) return false;
            if (!style.Setters.TryGetValue(key, out var v) || string.IsNullOrEmpty(v)) return false;
            if (v.StartsWith("#") && ColorUtility.TryParseHtmlString(v, out var c))
            {
                color = c;
                return true;
            }
            return false;
        }

        private static Color StyleColorOr(ImlStyle style, string key, Color fallback)
            => StyleColor(style, key, out var c) ? c : fallback;

        /// <summary>Hover/press tint helper, mirroring the IMGUI backend's 1.08x / 0.88x backgrounds.</summary>
        private static Color MultiplyColor(Color c, float factor) => new Color(c.r * factor, c.g * factor, c.b * factor, c.a);

        private static RectOffset ParseOffsets(string value)
        {
            if (string.IsNullOrEmpty(value)) return new RectOffset();
            var parts = value.Split(',');
            int top, right, bottom, left;
            if (parts.Length == 1 && int.TryParse(parts[0].Trim(), out var all)) top = right = bottom = left = all;
            else if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out var vert) && int.TryParse(parts[1].Trim(), out var horz))
            { top = bottom = vert; left = right = horz; }
            else if (parts.Length == 4
                && int.TryParse(parts[0].Trim(), out top)
                && int.TryParse(parts[1].Trim(), out right)
                && int.TryParse(parts[2].Trim(), out bottom)
                && int.TryParse(parts[3].Trim(), out left)) { }
            else return new RectOffset();
            return new RectOffset(left, right, top, bottom);
        }

        private void Log(string message)
        {
            if (LogDelegate != null) LogDelegate(message);
            else Debug.Log($"[Iris.Iml] {message}");
        }

        // ========== Public API ==========

        public void SetDataContext(object data)
        {
            _dataContext = new BindingContext(data);
            _evaluator = new ExpressionEvaluator(_dataContext as BindingContext ?? new BindingContext(data));
            _dataContext.PropertyChanged += OnDataContextPropertyChanged;
            foreach (var kv in _registeredFunctions)
                _evaluator.RegisterFunction(kv.Key, kv.Value);
            _dirty = true;
        }

        public void RegisterHandler(string name, Action handler) => _handlers[name] = handler;

        public void RegisterHandler<T>(string name, Action<T> handler)
        {
            _genericHandlers[name] = obj =>
            {
                if (obj is T typed)
                {
                    handler(typed);
                    return;
                }
                // Silent default(T) here hid a real bug for a while (ForEach handlers got
                // null because `item` was out of scope at click time), so say it loudly.
                Debug.LogWarning(
                    $"[Iris.Iml] handler '{name}' expected {typeof(T).Name}, got " +
                    $"{(obj == null ? "null" : obj.GetType().Name)}; value dropped.");
            };
        }

        public void RegisterHandler(string name, Action<object> handler) => _genericHandlers[name] = handler;

        /// <summary>
        /// Write a value back to the data context at the given property path.
        /// Used by input controls (Switch, Checkbox, Slider, TextField, ...) when the
        /// user changes a value. Without this, the bound CLR field
        /// (e.g. <c>Settings.judgeText.tooEarly</c>) stays at its old value, and
        /// downstream <c>Save()</c> writes the stale value to disk.
        /// </summary>
        public void SetContextValue(string propertyPath, object value)
        {
            _dataContext?.SetValue(propertyPath, value);
        }

        public void RegisterFunction(string name, Func<object[], object> func)
        {
            _registeredFunctions[name] = func;
            _evaluator?.RegisterFunction(name, func);
        }

        public void RegisterDrawHandler(string name, Action<Rect, RendererInternal.DrawArgs> handler)
        {
            _drawHandlers[name] = handler;
        }

        public void SetHotReload(bool enabled)
        {
            _hotReloadEnabled = enabled;
            if (enabled && !string.IsNullOrEmpty(CurrentFilePath)) StartFileWatcher();
            else StopFileWatcher();
        }

        private void StartFileWatcher()
        {
            StopFileWatcher();
            var directory = Path.GetDirectoryName(CurrentFilePath);
            var fileName = Path.GetFileName(CurrentFilePath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName)) return;
            if (!Directory.Exists(directory)) return;
            try
            {
                _fileWatcher = new FileSystemWatcher(directory, fileName);
                _fileWatcher.Changed += OnFileChanged;
                _fileWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Iris.Iml] Failed to watch {CurrentFilePath}: {ex.Message}");
            }
        }

        private void StopFileWatcher()
        {
            if (_fileWatcher == null) return;
            try
            {
                _fileWatcher.EnableRaisingEvents = false;
                _fileWatcher.Changed -= OnFileChanged;
                _fileWatcher.Dispose();
            }
            catch { }
            _fileWatcher = null;
        }

        private void OnFileChanged(object sender, FileSystemEventArgs e)
        {
            if (Time.realtimeSinceStartup - _lastReloadTime > ReloadCooldown)
            {
                _lastReloadTime = Time.realtimeSinceStartup;
                LoadFile(CurrentFilePath);
            }
        }

        public void LoadFile(string filePath)
        {
            CurrentFilePath = filePath;
            _document = _parser.Parse(filePath);
            ProcessResources();
            _dirty = true;
            if (_hotReloadEnabled) StartFileWatcher();
        }

        public void LoadContent(string imlContent, string basePath = "")
        {
            _document = _parser.ParseContent(imlContent, basePath);
            CurrentFilePath = string.IsNullOrEmpty(basePath)
                ? CurrentFilePath
                : Path.Combine(basePath, "_generated.iml");
            ProcessResources();
            _dirty = true;
        }

        public void Render(string filePath)
        {
            if (!string.Equals(CurrentFilePath, filePath, StringComparison.OrdinalIgnoreCase))
                LoadFile(filePath);
            RebuildUI();
        }

        /// <summary>Rebuild the UI from the currently loaded document. Use after LoadContent
        /// to render an in-memory IML string (e.g. dynamically generated) without a file on disk.</summary>
        public void Rebuild() => RebuildUI();

        /// <summary>How the generated wrapper sizes itself inside its parent.</summary>
        public enum WrapperFit
        {
            /// <summary>Centered modal that hugs its content on both axes (dialogs).</summary>
            Centered,

            /// <summary>Fills the parent's width and hugs its height (settings panel).</summary>
            StretchWidth,
        }

        /// <summary>Wrapper sizing mode. Defaults to a centered modal.</summary>
        public WrapperFit Fit { get; set; } = WrapperFit.Centered;

        /// <summary>
        /// Delay before a data-context change triggers a rebuild while the user is
        /// interacting with a continuous control (text field, slider). Without it every
        /// keystroke/drag step rebuilt the entire tree.
        /// </summary>
        public float InputRebuildDelay { get; set; } = 0.2f;

        private float _lastContinuousInputTime = -1f;
        private bool _suppressForceRebuildOnce;
        private int _rebuildVersion;

        /// <summary>Monotonically incremented each time <see cref="RebuildUI"/> completes.</summary>
        public int RebuildVersion => _rebuildVersion;

        /// <summary>Called by continuous controls (text input, slider drag).</summary>
        private void MarkContinuousInput()
        {
            _lastContinuousInputTime = Time.unscaledTime;
            // The handler that follows is a value change, not a structural one: it must
            // not force a re-render (the control already shows its own state).
            _suppressForceRebuildOnce = true;
        }

        /// <summary>True while the user is actively typing/dragging a control.</summary>
        private bool IsContinuousInputActive
            => (_lastContinuousInputTime >= 0f
                && Time.unscaledTime - _lastContinuousInputTime < InputRebuildDelay)
               // Keep CJK IME composition alive so uncommitted text is never dropped.
               || !string.IsNullOrEmpty(Input.compositionString)
               // Any held mouse button counts: dragging a slider or the window must not
               // have the tree rebuilt underneath the pointer.
               || Input.GetMouseButton(0);

        /// <summary>
        /// When true, <see cref="Tick"/> rebuilds the tree whenever the data context
        /// reports a change. Off by default: rebuilding throws away the whole hierarchy,
        /// so an auto-rebuild would steal focus and reset scroll state on every keystroke.
        /// Hosts that re-render imperatively (tabs, search results) should call
        /// <see cref="MarkDirty"/> + <see cref="Rebuild"/> at the right moment instead.
        /// </summary>
        public bool AutoRebuildOnChange { get; set; }

        /// <summary>Mark the tree stale; the next <see cref="Tick"/> rebuilds it.</summary>
        public void MarkDirty() => _dirty = true;

        /// <summary>Mark the tree stale and force a real re-render (not just text refresh).</summary>
        public void RequestRebuild()
        {
            _forceRebuild = true;
            _dirty = true;
        }

        /// <summary>Re-evaluate bound text labels in place (no rebuild).</summary>
        public void RefreshTexts() => RefreshTextValues();

        /// <summary>Per-frame host hook: handles hot reload and (optionally) dirty refreshes.</summary>
        public void Tick()
        {
            if (_hotReloadEnabled && Input.GetKeyDown(KeyCode.R) && Input.GetKey(KeyCode.LeftControl))
                LoadFile(CurrentFilePath);

            if (!_dirty || !AutoRebuildOnChange) return;

            // 1. Wait briefly while the user is actively typing/dragging or composing IME text
            //    so rapid keystrokes and uncommitted CJK text aren't interrupted.
            if (IsContinuousInputActive) return;

            // 2. UGUI objects persist. Only rebuild when the *structure* changed (tab
            //    switch, search results changed, expanded info section, different ForEach
            //    item count). For pure value changes (like typing in a normal TextField)
            //    the existing controls already show the new state — refresh labels in place
            //    and leave focus/caret untouched.
            var structure = ComputeStructureHash();
            if (structure == _structureHash && (!_forceRebuild || IsTextInputFocused()))
            {
                RefreshTextValues();
                _dirty = false;
                return;
            }

            RebuildUI();
        }

        private string _structureHash = "";
        private bool _forceRebuild;

        /// <summary>
        /// Any event handler may change what should be displayed (highlighting, list
        /// contents, expanded sections). Those are not always visible in the structural
        /// hash, so a handler always triggers a real re-render — just never while the user
        /// is typing (see Tick), which is what used to break the caret.
        /// </summary>
        /// <summary>
        /// Marks a control whose listeners must be ignored: destroying a rebuilt
        /// InputField fires onEndEdit/onValueChanged, which would re-trigger the handler
        /// that marks the tree dirty — an endless rebuild loop that looked like "clicking
        /// the field loses focus".
        /// Public so the host can restore focus by <see cref="FieldId"/> after a rebuild.
        /// </summary>
        public class SuppressOnDestroy : MonoBehaviour
        {
            public bool Suppressed;

            /// <summary>
            /// Stable identity of the logical field (its value binding). Focus is restored
            /// by this id, not by GameObject name: every slider value box is called
            /// "ValueField", so name matching activated the wrong one.
            /// </summary>
            public string? FieldId;
        }

        /// <summary>Flag a subtree that is about to be destroyed.</summary>
        private static void SuppressSubtree(GameObject root)
        {
            if (root == null) return;
            foreach (var guard in root.GetComponentsInChildren<SuppressOnDestroy>(true))
                guard.Suppressed = true;
        }

        private bool _rebuilding;

        private void MarkHandlerInvoked()
        {
            // Handlers fired by teardown/creation during a rebuild must not schedule
            // another rebuild (that is what kept the caret from ever settling).
            if (_rebuilding) return;

            if (_suppressForceRebuildOnce)
            {
                // Value-only change from a slider/text field: the control already shows it.
                // A structural difference will still be detected by the hash in Tick().
                _suppressForceRebuildOnce = false;
                _dirty = true;
                return;
            }

            _forceRebuild = true;
            _dirty = true;
        }

        /// <summary>Text nodes recorded during the last build, for in-place value refresh.</summary>
        private readonly List<TextNode> _textNodes = new();

        private sealed class TextNode
        {
            public ImlElement Element;
            public Text Text;
            /// <summary>ForEach variables in scope when this label was built (e.g. "item").</summary>
            public Dictionary<string, object> Scope;
        }

        /// <summary>
        /// Re-evaluate every bound text label in place. This is the "patch" path: no
        /// GameObjects are created or destroyed, so focus, hover and scroll survive.
        /// Loop scopes are restored, otherwise labels generated by &lt;ForEach&gt;
        /// ("item.displayName") would evaluate against a null item and go blank.
        /// </summary>
        private void RefreshTextValues()
        {
            foreach (var entry in _textNodes)
            {
                var element = entry.Element;
                var text = entry.Text;
                if (element == null || text == null) continue;
                // Only labels bound through a text="…" attribute are refreshed; content
                // supplied by child nodes is handled by the structural pass.
                if (!element.HasAttribute("text")) continue;
                // The Text inside an InputField mirrors the user's input: leave it alone.
                var owner = text.GetComponentInParent<InputField>();
                if (owner != null) continue;

                string value = null;
                WithScope(entry.Scope, () => value = ResolveAttributeValue(element, "text"));
                if (value != null && !string.Equals(text.text, value, StringComparison.Ordinal))
                    text.text = value;
            }
        }

        /// <summary>Destroy the generated hierarchy (canvas + widgets).</summary>
        public void Dispose()
        {
            StopFileWatcher();
            if (_rootObject != null)
            {
                UnityEngine.Object.Destroy(_rootObject);
                _rootObject = null;
            }
        }

        public void OnGUI() { } // No-op for GO renderer

        // ========== Document / resources ==========

        private void ProcessResources()
        {
            if (_document?.Root == null) return;
            // Clear before repopulating so a subsequent LoadFile doesn't carry over styles
            // from the previous IML file.
            _styleCache.Clear();
            _selectorStyles.Clear();
            _parsedRefs.Clear();
            _referenceCache.Clear();
            _defaultTextStyle = null;
            foreach (var child in _document.Root.Children)
                if (child is ImlElement e && e.TagName == "Resources")
                    ProcessResourceElement(e);
        }

        private void ProcessResourceElement(ImlElement element)
        {
            foreach (var child in element.Children)
                if (child is ImlElement ce)
                {
                    if (ce.TagName == "Reference")
                    {
                        var path = ce.GetString("path");
                        if (!string.IsNullOrEmpty(path))
                            ProcessReferencedFile(path);
                    }
                    else if (ce.TagName == "Style")
                    {
                        var style = ParseStyle(ce);
                        if (!string.IsNullOrEmpty(style.Name))
                            _styleCache[style.Name.ToLowerInvariant()] = style;
                        if (style.Selector != null)
                            _selectorStyles.Add(style);
                    }
                }

            // Resolve style inheritance (extends)
            foreach (var kv in _styleCache)
                ResolveExtends(kv.Value, new HashSet<string>());

            // Sort selectors by specificity ascending so GetEffectiveStyle can
            // apply them in order (later = higher specificity = wins).
            _selectorStyles.Sort((a, b) => a.Selector.Specificity.CompareTo(b.Selector.Specificity));
        }

        private void ResolveExtends(ImlStyle style, HashSet<string> visited)
        {
            if (string.IsNullOrEmpty(style.Extends)) return;
            if (string.IsNullOrEmpty(style.Name) || !visited.Add(style.Name.ToLowerInvariant()))
            {
                Debug.LogWarning($"[Iris.Iml] Circular style inheritance detected for '{style.Name}'");
                return;
            }
            if (_styleCache.TryGetValue(style.Extends.ToLowerInvariant(), out var parent))
            {
                ResolveExtends(parent, visited);
                foreach (var kv in parent.Setters)
                    if (!style.Setters.ContainsKey(kv.Key))
                        style.Setters[kv.Key] = kv.Value;
            }
            style.Extends = null;
        }

        private void RenderReference(ImlElement element, Transform parent)
        {
            // Per spec: use "path" attribute with @ prefix; "src" kept for compatibility.
            var path = element.GetString("path");
            if (string.IsNullOrEmpty(path)) path = element.GetString("src");
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                var refPath = ResolveReferencePath(path);
                if (!File.Exists(refPath))
                {
                    Debug.LogWarning($"[Iris.Iml] Reference file not found: {refPath}");
                    return;
                }

                if (!_referenceCache.TryGetValue(refPath, out var refDoc))
                {
                    refDoc = _parser.Parse(refPath);
                    _referenceCache[refPath] = refDoc;
                    ProcessReferencedResources(refDoc);
                }

                if (refDoc?.Root != null)
                {
                    _docStack.Add(refDoc);
                    try
                    {
                        BuildElement(refDoc.Root, parent);
                    }
                    finally
                    {
                        _docStack.RemoveAt(_docStack.Count - 1);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Iris.Iml] Failed to render reference: {path} - {ex.Message}");
            }
        }

        private void ProcessReferencedFile(string path)
        {
            try
            {
                var refPath = ResolveReferencePath(path);
                if (!File.Exists(refPath)) return;
                if (_parsedRefs.Contains(refPath)) return;
                _parsedRefs.Add(refPath);
                var refDoc = _parser.Parse(refPath);
                _referenceCache[refPath] = refDoc;
                ProcessReferencedResources(refDoc);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Iris.Iml] Failed to process referenced resources: {path} - {ex.Message}");
            }
        }

        private void ProcessReferencedResources(ImlDocument doc)
        {
            if (doc?.Root == null) return;
            foreach (var child in doc.Root.Children)
                if (child is ImlElement e && e.TagName == "Resources")
                    ProcessResourceElement(e);
        }

        private string ResolveReferencePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            var basePath = Path.GetDirectoryName(CurrentFilePath) ?? "";
            if (path.StartsWith("@/"))
                return Path.GetFullPath(Path.Combine(basePath, "..", "..", path.Substring(2)));
            if (path.StartsWith("@"))
                return Path.GetFullPath(Path.Combine(basePath, path.Substring(1)));
            return Path.GetFullPath(Path.Combine(basePath, path));
        }

        private ImlStyle ParseStyle(ImlElement element)
        {
            var style = new ImlStyle
            {
                Name = element.GetString("name"),
                Extends = element.GetString("extends"),
                Selector = StyleSelector.Parse(element.GetString("on"))
            };
            foreach (var child in element.Children)
                if (child is ImlElement ce)
                {
                    if (ce.TagName == "Setter")
                    {
                        var prop = ce.GetString("property");
                        if (!string.IsNullOrEmpty(prop)) style.Setters[prop] = ce.GetString("value") ?? "";
                    }
                    else
                    {
                        var val = ce.GetString("value");
                        if (!string.IsNullOrEmpty(val)) style.Setters[ce.TagName] = val;
                    }
                }
            return style;
        }

        private ImlElement FindTemplate(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            // Innermost document wins: a ForEach inside a referenced file must resolve
            // templates declared next to it, not in the entry document.
            for (int i = _docStack.Count - 1; i >= 0; i--)
            {
                var found = FindTemplateIn(_docStack[i], name);
                if (found != null) return found;
            }
            var root = FindTemplateIn(_document, name);
            if (root != null) return root;
            foreach (var doc in _referenceCache.Values)
            {
                var found = FindTemplateIn(doc, name);
                if (found != null) return found;
            }
            return null;
        }

        private static ImlElement FindTemplateIn(ImlDocument doc, string name)
        {
            if (doc?.Root == null) return null;
            foreach (var child in doc.Root.Children)
            {
                if (child is ImlElement element && element.TagName == "Resources")
                {
                    foreach (var resource in element.Children)
                    {
                        if (resource is ImlElement res && res.TagName == "Template" && res.GetString("name") == name)
                            return res;
                    }
                }
            }
            return null;
        }

        // ========== Hierarchy ==========

        private Transform EnsureRoot()
        {
            if (_rootObject == null)
            {
                // Always give the root a RectTransform: it is the layout host when we are
                // parented into someone else's canvas, and LayoutRebuilder needs it.
                _rootObject = new GameObject("IrisCanvas", typeof(RectTransform));
                bool hosted = ParentTransform != null;
                _rootObject.transform.SetParent(ParentTransform, false);

                // DontDestroyOnLoad only works on root objects; when hosted, our lifetime
                // is tied to the host's own canvas (which is already persistent).
                if (!hosted)
                    UnityEngine.Object.DontDestroyOnLoad(_rootObject);

                if (!hosted)
                {
                    var canvas = _rootObject.AddComponent<Canvas>();
                    canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    canvas.sortingOrder = 32767;
                    _rootObject.AddComponent<CanvasScaler>();
                    _rootObject.AddComponent<GraphicRaycaster>();
                }
                else
                {
                    // Hosted mode: the parent slot measures us (panel, scroll view), so act
                    // as a pass-through container. Decided by ParentTransform rather than by
                    // searching for an ancestor canvas: GetComponentInParent skips inactive
                    // objects, and the panel is built while hidden �?that used to make us
                    // add a nested ScreenSpaceOverlay canvas, which ignores its parent's
                    // RectTransform and drops the whole tree at the screen origin.
                    var passThrough = _rootObject.AddComponent<VerticalLayoutGroup>();
                    passThrough.childControlWidth = Fit == WrapperFit.StretchWidth;
                    passThrough.childControlHeight = true;
                    // "control" + !forceExpand = shrink to preferred; the hosted tree
                    // must fill the slot instead.
                    passThrough.childForceExpandWidth = Fit == WrapperFit.StretchWidth;
                    passThrough.childForceExpandHeight = false;
                    passThrough.childAlignment = TextAnchor.UpperLeft;
                    // No ContentSizeFitter: the host slot controls our height, and a
                    // fitter would fight it (the classic "fitter + layout group" loop).
                }
            }
            return _rootObject.transform;
        }

        private GameObject? _preservedField;
        private string? _preservedFieldId;

        private void RebuildUI()
        {
            if (_document?.Root == null || _dataContext == null)
            {
                Debug.LogWarning("[IrisGoRenderer] RebuildUI skipped: document or dataContext null");
                _dirty = false;
                return;
            }

            var root = EnsureRoot();

            // Preserve the live focused InputField across rebuilds so EventSystem selection,
            // native caret position, selection range, and CJK IME composition never reset.
            _preservedField = null;
            _preservedFieldId = null;
            var es = EventSystem.current;
            if (es != null)
            {
                var sel = es.currentSelectedGameObject;
                if (sel != null && sel.transform.IsChildOf(root) && sel.GetComponent<InputField>() != null)
                {
                    var selGuard = sel.GetComponent<SuppressOnDestroy>();
                    if (selGuard != null && !string.IsNullOrEmpty(selGuard.FieldId))
                    {
                        _preservedField = sel;
                        _preservedFieldId = selGuard.FieldId;
                        sel.transform.SetParent(root, false);
                    }
                }
            }

            // Hide old children immediately and destroy them at end of frame. A plain Destroy()
            // would leave them visible (and raycastable) for the rest of the frame,
            // stacking a second copy of the tree on top of the new one.
            for (int i = root.childCount - 1; i >= 0; i--)
            {
                var old = root.GetChild(i).gameObject;
                if (old == _preservedField) continue;
                // Ignore the onEndEdit/onValueChanged that destroying a control fires.
                SuppressSubtree(old);
                old.SetActive(false);
                UnityEngine.Object.Destroy(old);
            }

            _rebuilding = true;

            _docStack.Clear();
            _docStack.Add(_document);
            _rowsWithFill.Clear();
            _textNodes.Clear();

            try
            {
                // DialogWrapper hosts the document.
                //
                // It needs a LayoutGroup, not just a ContentSizeFitter: ContentSizeFitter
                // is not an ILayoutElement, so a fitter-only rect reports a preferred size
                // of 0 to whatever measures it (another layout group, or a parent that
                // scrolls it) and the whole tree collapses to nothing.
                var wrapperGo = new GameObject("DialogWrapper", typeof(RectTransform));
                var wrapperRect = wrapperGo.GetComponent<RectTransform>();
                bool stretch = Fit == WrapperFit.StretchWidth;
                if (stretch)
                {
                    // Host panel: fill its width, hug the height (scroll view content).
                    wrapperRect.anchorMin = Vector2.zero;
                    wrapperRect.anchorMax = Vector2.one;
                    wrapperRect.pivot = new Vector2(0.5f, 0.5f);
                    wrapperRect.offsetMin = Vector2.zero;
                    wrapperRect.offsetMax = Vector2.zero;
                }
                else
                {
                    // Standalone modal: centered, sized by its content.
                    wrapperRect.anchorMin = new Vector2(0.5f, 0.5f);
                    wrapperRect.anchorMax = new Vector2(0.5f, 0.5f);
                    wrapperRect.pivot = new Vector2(0.5f, 0.5f);
                    wrapperRect.anchoredPosition = Vector2.zero;
                    wrapperRect.sizeDelta = Vector2.zero;
                }

                // childControl* = false: the tree's own fitters/layout elements keep
                // their sizes; the wrapper group only measures them.
                var wrapperGroup = wrapperGo.AddComponent<VerticalLayoutGroup>();
                wrapperGroup.childControlWidth = true;
                wrapperGroup.childControlHeight = true;
                // In a hosted panel the document root must fill the panel width;
                // with control on and expand off it would shrink to its preferred width.
                wrapperGroup.childForceExpandWidth = stretch;
                wrapperGroup.childForceExpandHeight = false;
                wrapperGroup.childAlignment = TextAnchor.UpperCenter;

                // Only a standalone dialog needs to measure itself: its parent is the
                // canvas, not a layout group. A hosted tree is sized by its host slot.
                if (!stretch)
                {
                    var wrapperCsf = wrapperGo.AddComponent<ContentSizeFitter>();
                    wrapperCsf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
                    wrapperCsf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                }
                wrapperGo.transform.SetParent(root, false);

                BuildElement(_document.Root, wrapperGo.transform);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[IrisGoRenderer] RebuildUI error: {ex}");
            }
            finally
            {
                _docStack.Clear();
                if (_preservedField != null)
                {
                    SuppressSubtree(_preservedField);
                    _preservedField.SetActive(false);
                    UnityEngine.Object.Destroy(_preservedField);
                    _preservedField = null;
                    _preservedFieldId = null;
                }
            }

            // Resolve sizes now instead of next frame: hosts measure this tree
            // (scroll views, centered dialogs) right after building it. Inactive
            // hierarchies have no layout pass to force, so skip that case.
            if (_rootObject != null && _rootObject.activeInHierarchy)
            {
                var rootRect = _rootObject.GetComponent<RectTransform>();
                if (rootRect != null) LayoutRebuilder.ForceRebuildLayoutImmediate(rootRect);
            }

            if (ParentTransform != null)
            {
                var rect = _rootObject.GetComponent<RectTransform>();
                if (rect != null && rect.rect.height < 1f)
                {
                    // Every node in the chain needs an ILayoutElement to report a size;
                    // a missing one silently collapses the whole panel.
                    Debug.LogWarning(
                        $"[IrisGoRenderer] Hosted tree collapsed to zero height ({rect.rect.width:F0}x{rect.rect.height:F0}) �?" +
                        "an element without an ILayoutElement is measuring as nothing.");
                }

                if (!_layoutDumped)
                {
                    _layoutDumped = true;
                    Debug.Log("[IrisGoRenderer] hosted layout:\n" + DescribeChain(_rootObject.transform));
                }
            }

            _dirty = false;
            _forceRebuild = false;
            _structureHash = ComputeStructureHash();
            _rebuildVersion++;
            _rebuilding = false;
        }

        private void BuildElement(ImlElement element, Transform parent)
        {
            if (element == null) return;

            // Handle If conditions
            if (element.TagName == "If")
            {
                var cond = element.GetExpression("condition");
                if (!string.IsNullOrEmpty(cond) && !_evaluator.EvaluateBoolean(cond))
                    return;
            }

            // Handle visible
            if (element.HasAttribute("visible"))
            {
                var vis = element.GetExpression("visible");
                if (!string.IsNullOrEmpty(vis) && !_evaluator.EvaluateBoolean(vis))
                    return;
            }

            switch (element.TagName)
            {
                case "Iris":
                case "If":
                case "":
                    BuildChildren(element, parent);
                    break;

                case "HBox":
                case "VBox":
                case "View":
                    BuildContainer(element, parent);
                    break;

                case "Text":
                    BuildText(element, parent);
                    break;

                case "Link":
                    BuildLink(element, parent);
                    break;

                case "Button":
                    BuildButton(element, parent);
                    break;

                case "Switch":
                    BuildSwitch(element, parent);
                    break;

                case "Checkbox":
                    BuildCheckbox(element, parent);
                    break;

                case "Slider":
                    BuildSlider(element, parent);
                    break;

                case "TextField":
                    BuildTextField(element, parent, false);
                    break;

                case "TextArea":
                    BuildTextField(element, parent, true);
                    break;

                case "Separator":
                    BuildSeparator(element, parent);
                    break;

                case "Spacer":
                case "Box":
                    BuildSpacer(element, parent);
                    break;

                case "Icon":
                    BuildIcon(element, parent);
                    break;

                case "Image":
                    BuildImage(element, parent);
                    break;

                case "ScrollView":
                    BuildScrollView(element, parent);
                    break;

                case "Fill":
                    BuildFill(parent);
                    break;

                case "ArrowButton":
                    BuildArrowButton(element, parent);
                    break;

                case "Selector":
                    BuildSelector(element, parent);
                    break;

                case "ForEach":
                    BuildForEach(element, parent);
                    break;

                case "CustomCanvas":
                    BuildCustomCanvas(element, parent);
                    break;

                case "Reference":
                    RenderReference(element, parent);
                    break;

                // Meta tags �?skip
                case "Resources":
                case "Style":
                case "Template":
                case "StyleSelector":
                case "Case":
                case "Slot":
                case "References":
                    break;

                default:
                    Debug.LogWarning($"[Iris.Iml] Unknown element: {element.TagName}");
                    break;
            }
        }

        private void BuildChildren(ImlElement element, Transform parent)
        {
            foreach (var child in element.Children)
            {
                if (child is ImlElement e) BuildElement(e, parent);
                else
                {
                    var text = GetChildText(child);
                    if (!string.IsNullOrEmpty(text)) BuildPlainText(text, parent);
                }
            }
        }

        private string GetChildText(object child)
        {
            if (child is string s) return s;
            if (child is ExpressionValue ev && !string.IsNullOrWhiteSpace(ev.Expression))
            {
                try { return _evaluator.Evaluate(ev.Expression)?.ToString() ?? ""; }
                catch { return ""; }
            }
            return "";
        }

        /// <summary>Raw text child (literal or {expr}) rendered with the default text style.</summary>
        private Text BuildPlainText(string text, Transform parent)
        {
            var go = new GameObject("Text", typeof(RectTransform));
            var txt = go.AddComponent<Text>();
            txt.text = text;
            var style = DefaultTextStyle();
            txt.color = StyleColorOr(style, "color", Color.white);
            txt.font = ImlFonts.For(txt.text);
            txt.fontSize = Mathf.Max(StyleInt(style, "fontSize", 14), 8);
            txt.alignment = ParseTextAlign(style);
            txt.supportRichText = true;
            go.transform.SetParent(parent, false);
            return txt;
        }

        /// <summary>
        /// Style lookup for bare text children. Uses a synthetic &lt;Text/&gt; element so a
        /// literal child picks up the same theme rules as an explicit <c>&lt;Text&gt;</c>.
        /// </summary>
        private ImlStyle _defaultTextStyle;
        private ImlStyle DefaultTextStyle()
            => _defaultTextStyle ??= GetEffectiveStyle(new ImlElement { TagName = "Text" });

        // ---- Layout primitives ----

        private void BuildFill(Transform parent)
        {
            // Flexible space: add an expanding layout element.
            // In a HorizontalLayoutGroup, only flexibleWidth matters;
            // in a VerticalLayoutGroup, only flexibleHeight matters.
            // Set both so <Fill /> works in either direction.
            var fill = new GameObject("Fill", typeof(LayoutElement));
            var leFill = fill.GetComponent<LayoutElement>();
            var parentLg = parent.GetComponent<HorizontalOrVerticalLayoutGroup>();
            if (parentLg is HorizontalLayoutGroup)
                leFill.flexibleWidth = 1;
            else if (parentLg is VerticalLayoutGroup)
                leFill.flexibleHeight = 1;
            else
            {
                leFill.flexibleWidth = 1;
                leFill.flexibleHeight = 1;
            }
            fill.transform.SetParent(parent, false);
        }

        private void BuildContainer(ImlElement element, Transform parent)
        {
            bool isHorizontal = element.TagName == "HBox";
            var go = new GameObject(element.TagName, typeof(RectTransform));

            HorizontalOrVerticalLayoutGroup lg;
            if (isHorizontal)
            {
                var hlg = go.AddComponent<HorizontalLayoutGroup>();
                lg = hlg;
            }
            else
            {
                var vlg = go.AddComponent<VerticalLayoutGroup>();
                lg = vlg;
            }

            // One layout authority per axis: the group sizes its children from their
            // preferred sizes. Containers therefore never carry a ContentSizeFitter �?            // a fitter on the same axis as the parent's control fights the parent and
            // produces oscillating (or wildly inflated) heights.
            //   VBox: stretch children horizontally, hug their heights.
            //   HBox: keep children at their preferred sizes (Fill takes the slack).
            lg.childControlWidth = true;
            lg.childForceExpandWidth = !isHorizontal;
            lg.childControlHeight = true;
            lg.childForceExpandHeight = false;

            var style = GetEffectiveStyle(element);

            // fixed width / height (from inline attribute, supports {expr})
            var wStr = element.HasAttribute("width") ? ResolveAttributeValue(element, "width") : "";
            var hStr = element.HasAttribute("height") ? ResolveAttributeValue(element, "height") : "";
            var explicitSize = false;

            var le = go.AddComponent<LayoutElement>();
            if (float.TryParse(wStr, out var w) && w > 0)
            {
                le.preferredWidth = w;
                le.minWidth = w;
                explicitSize = true;
            }
            if (float.TryParse(hStr, out var h) && h > 0)
            {
                le.preferredHeight = h;
                le.minHeight = h;
                explicitSize = true;
            }

            // Style-level width/height behave like the attributes.
            if (StyleFloat(style, "width", -1f) > 0)
            {
                le.preferredWidth = StyleFloat(style, "width");
                le.minWidth = le.preferredWidth;
                explicitSize = true;
            }
            if (StyleFloat(style, "height", -1f) > 0)
            {
                le.preferredHeight = StyleFloat(style, "height");
                le.minHeight = le.preferredHeight;
                explicitSize = true;
            }
            if (StyleFloat(style, "minWidth", -1f) > 0) le.minWidth = StyleFloat(style, "minWidth");
            if (StyleFloat(style, "minHeight", -1f) > 0) le.minHeight = StyleFloat(style, "minHeight");
            if (StyleFloat(style, "maxWidth", -1f) > 0) le.flexibleWidth = 0f;

            // gap (from inline or style) + the theme's base sibling margin.
            // The IMGUI engine inserted Resolution.Margin (8px) between every pair of
            // siblings on top of the IML's gap; without it the UGUI panel reads as much
            // more cramped than the old layout.
            var gapStr = element.GetString("gap");
            if (string.IsNullOrEmpty(gapStr)) gapStr = StyleString(style, "gap");
            int gap = int.TryParse(gapStr, out var parsedGap) && parsedGap > 0 ? parsedGap : 0;
            lg.spacing = gap + S(SiblingSpacing);

            // padding from style
            ApplyContainerPadding(style, lg, "padding");

            // flex alignment: `align="center"` attribute (used all over the IML) plus
            // justifyContent/alignItems style setters.
            ApplyFlexAlignment(style, lg, isHorizontal);
            ApplyAlignAttribute(element, lg, isHorizontal);

            // common style + background
            ApplyCommonStyle(go, element, style);

            if (style.Setters.ContainsKey("background") || StyleInt(style, "radius") > 0)
            {
                var img = go.AddComponent<Image>();
                ApplyBackgroundStyle(img, style);
            }

            go.transform.SetParent(parent, false);

            // LayoutGroup has no margin channel. The IMGUI backend emulated margin with a
            // leading Space(), so insert the equivalent spacer first: a vertical offset for
            // VBox, a flexible left indent for HBox.
            if (StyleInt(style, "margin") > 0)
            {
                int margin = StyleInt(style, "margin");
                if (isHorizontal)
                {
                    // Fixed-width leading indent. A flexible spacer here would compete
                    // with <Fill/> for the leftover space and drag the label towards the
                    // middle of the row instead of indenting it by a fixed amount.
                    var indent = new GameObject("Margin", typeof(RectTransform));
                    var indentLe = indent.AddComponent<LayoutElement>();
                    indentLe.preferredWidth = margin;
                    indentLe.minWidth = margin;
                    indentLe.flexibleWidth = 0f;
                    indent.transform.SetParent(go.transform, false);
                }
                else
                {
                    BuildSpacerRaw(margin, go.transform);
                }
            }

            // Slot images + flow children
            var bgSlots = new List<ImlElement>();
            var fgSlots = new List<ImlElement>();
            var flowChildren = new List<object>();
            foreach (var child in element.Children)
            {
                if (child is ImlElement ce)
                {
                    var slot = ce.GetString("slot")?.ToLowerInvariant();
                    if (slot == "background") bgSlots.Add(ce);
                    else if (slot == "foreground") fgSlots.Add(ce);
                    else flowChildren.Add(ce);
                }
                else flowChildren.Add(child);
            }

            foreach (var bg in bgSlots) BuildSlotImage(bg, go.transform);
            // Remember whether this row has a <Fill/>: labels in rows without one must
            // wrap and take the remaining width, labels next to a Fill hug their text.
            _rowsWithFill[go.transform] = flowChildren.Any(c => c is ImlElement fe && fe.TagName == "Fill");
            foreach (var child in flowChildren)
            {
                if (child is ImlElement e) BuildElement(e, go.transform);
                else
                {
                    var text = GetChildText(child);
                    if (!string.IsNullOrEmpty(text)) BuildPlainText(text, go.transform);
                }
            }
            foreach (var fg in fgSlots) BuildSlotImage(fg, go.transform);
        }

        private void BuildText(ImlElement element, Transform parent)
        {
            var text = ResolveAttributeValue(element, "text");
            var go = new GameObject("Text", typeof(RectTransform));
            var txt = go.AddComponent<Text>();
            txt.text = text;
            txt.color = Color.white;
            txt.font = ImlFonts.For(txt.text);
            txt.supportRichText = element.GetString("richText") != "false";
            txt.alignment = TextAnchor.MiddleLeft;
            // Record for the in-place refresh path (see RefreshTextValues).
            _textNodes.Add(new TextNode { Element = element, Text = txt, Scope = SnapshotScope() });

            var style = GetEffectiveStyle(element);
            var fontSize = StyleInt(style, "fontSize", 14);
            if (fontSize > 0) txt.fontSize = fontSize;
            if (StyleColor(style, "color", out var color)) txt.color = color;
            txt.alignment = ParseTextAlign(style);

            // Wrapping: inside a horizontal layout the group sizes the label, not the other way
            // round, so a wrapping Text has no width to wrap at and measures as nothing.
            //   - row WITH <Fill/>: the label hugs its text, the Fill pushes the trailing
            //     control (switch/field) to the far edge �?single line, like IMGUI.
            //   - row WITHOUT <Fill/>: nothing else can take the slack, so let the label
            //     flex and wrap instead of overflowing out of the panel.
            var parentLg = parent?.GetComponent<HorizontalOrVerticalLayoutGroup>();
            bool insideRow = parentLg is HorizontalLayoutGroup;
            bool rowHasFill = insideRow && parent != null
                              && _rowsWithFill.TryGetValue(parent, out var hasFill) && hasFill;
            var noWrap = (insideRow && rowHasFill) || StyleString(style, "whiteSpace") == "nowrap";
            txt.horizontalOverflow = noWrap ? HorizontalWrapMode.Overflow : HorizontalWrapMode.Wrap;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            bool flexibleLabel = insideRow && !rowHasFill;

            // Width/height from the element attributes (used by fixed-size labels).
            var le = go.AddComponent<LayoutElement>();
            if (float.TryParse(element.GetString("width"), out var w) && w > 0)
            {
                le.preferredWidth = w;
                le.minWidth = w;
                le.flexibleWidth = 0;
            }
            if (float.TryParse(element.GetString("height"), out var h) && h > 0)
            {
                le.preferredHeight = h;
                le.minHeight = h;
                le.flexibleHeight = 0;
            }
            if (StyleFloat(style, "flexGrow", -1f) > 0)
            {
                var pLg = parent?.GetComponent<HorizontalOrVerticalLayoutGroup>();
                if (pLg is HorizontalLayoutGroup) le.flexibleWidth = StyleFloat(style, "flexGrow");
                else le.flexibleHeight = StyleFloat(style, "flexGrow");
            }
            if (flexibleLabel) le.flexibleWidth = 1f;

            // IMGUI's text styles carried a vertical margin (title 8, subtitle 4). UGUI
            // has no margin channel, so pad the single-line Text by growing its box �?            // Text is middle-aligned, which produces the same spacing.
            int textMargin = StyleInt(style, "textMargin");
            if (textMargin > 0 && noWrap && le.preferredHeight <= 0f)
                le.preferredHeight = fontSize * 1.25f + textMargin * 2;

            ApplyCommonStyle(go, element, style);
            go.transform.SetParent(parent, false);
        }

        /// <summary>align= honors all four anchor positions; align= is horizontal only.</summary>
        private static TextAnchor ParseTextAlign(ImlStyle style)
        {
            switch (StyleString(style, "align").Trim().ToLowerInvariant())
            {
                case "left":
                case "start": return TextAnchor.MiddleLeft;
                case "right":
                case "end": return TextAnchor.MiddleRight;
                case "center": return TextAnchor.MiddleCenter;
                case "topleft": return TextAnchor.UpperLeft;
                case "topcenter": return TextAnchor.UpperCenter;
                case "topright": return TextAnchor.UpperRight;
                case "bottomleft": return TextAnchor.LowerLeft;
                case "bottomcenter": return TextAnchor.LowerCenter;
                case "bottomright": return TextAnchor.LowerRight;
                default: return TextAnchor.MiddleLeft;
            }
        }

        private static bool TryParseColor(ImlStyle style, out Color color) => StyleColor(style, "color", out color);

        private void BuildButton(ImlElement element, Transform parent)
        {
            var text = ResolveAttributeValue(element, "text");
            var command = element.GetString("command");
            var go = new GameObject("Button", typeof(RectTransform));

            // Image first (the Button component will set targetGraphic to this)
            var img = go.AddComponent<Image>();

            var btnStyle = GetEffectiveStyle(element);
            ApplyBackgroundStyle(img, btnStyle, true);

            var le = go.AddComponent<LayoutElement>();
            var widthStr = ResolveAttributeValue(element, "width");
            if (float.TryParse(widthStr, out var btnW) && btnW > 0)
            {
                le.preferredWidth = btnW;
                le.minWidth = btnW;
            }
            var heightStr = ResolveAttributeValue(element, "height");
            if (float.TryParse(heightStr, out var btnH) && btnH > 0)
            {
                le.preferredHeight = btnH;
                le.minHeight = btnH;
            }
            else if (StyleFloat(btnStyle, "height", -1f) > 0)
            {
                le.preferredHeight = StyleFloat(btnStyle, "height");
                le.minHeight = le.preferredHeight;
            }
            else
            {
                le.minHeight = S(32);
                le.preferredHeight = S(32);
            }
            if (StyleFloat(btnStyle, "width", -1f) > 0)
            {
                le.preferredWidth = StyleFloat(btnStyle, "width");
                le.minWidth = le.preferredWidth;
            }

            // Hover / pressed tint, matching the IMGUI backend's 1.08x / 0.88x backgrounds.
            var btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            var colors = btn.colors;
            colors.normalColor = Color.white;
            colors.selectedColor = Color.white;
            colors.highlightedColor = MultiplyColor(Color.white, 1.08f);
            colors.pressedColor = MultiplyColor(Color.white, 0.88f);
            colors.disabledColor = new Color(1f, 1f, 1f, 0.5f);
            colors.fadeDuration = 0.06f;
            btn.colors = colors;
            btn.onClick.AddListener(Capture(() =>
            {
                if (!string.IsNullOrEmpty(command)) InvokeCommand(command);
                HandleElementEvents(element);
            }));

            // Text child �?stretched to fill the button, centered alignment
            var padding = ParseOffsets(StyleString(btnStyle, "padding"));
            if (padding.left == 0 && padding.right == 0)
            {
                // Keep the caption off the rounded corners even without explicit padding.
                padding = new RectOffset(S(6), S(6), padding.top, padding.bottom);
            }
            var txtGo = new GameObject("Text", typeof(RectTransform));
            var txtRect = txtGo.GetComponent<RectTransform>();
            txtRect.anchorMin = Vector2.zero;
            txtRect.anchorMax = Vector2.one;
            txtRect.offsetMin = new Vector2(padding.left, padding.bottom);
            txtRect.offsetMax = new Vector2(-padding.right, -padding.top);
            var txt = txtGo.AddComponent<Text>();
            txt.text = text;
            // Buttons centre their caption (IMGUI's base style is MiddleCenter); only an
            // explicit align= should override that. Defaulting to MiddleLeft made the
            // label hug the left edge and get clipped by the rounded corners.
            txt.alignment = string.IsNullOrEmpty(StyleString(btnStyle, "align"))
                ? TextAnchor.MiddleCenter
                : ParseTextAlign(btnStyle);
            txt.font = ImlFonts.For(txt.text);
            txt.supportRichText = true;
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;

            var btnFontSize = StyleInt(btnStyle, "fontSize", 14);
            if (btnFontSize > 0) txt.fontSize = btnFontSize;
            if (StyleColor(btnStyle, "color", out var color2)) txt.color = color2;
            _textNodes.Add(new TextNode { Element = element, Text = txt, Scope = SnapshotScope() }); // in-place refresh

            // Auto-size to the caption: a LayoutElement with no preferred width makes the
            // button collapse to zero inside an HBox (UGUI then clips the label). Match
            // IMGUI, where a plain button hugged its content. Buttons with flexGrow share
            // the row width equally instead (tab bar).
            float grow = StyleFloat(btnStyle, "flexGrow", -1f);
            if (grow > 0f)
            {
                le.preferredWidth = 0f;
                le.minWidth = 0f;
                le.flexibleWidth = grow;
            }
            else if (le.preferredWidth <= 0f)
            {
                float textWidth = txt.preferredWidth;
                float autoWidth = Mathf.Max(textWidth + padding.left + padding.right + 12f, 48f);
                le.preferredWidth = autoWidth;
                le.minWidth = autoWidth;
            }

            txtGo.transform.SetParent(go.transform, false);
            go.transform.SetParent(parent, false);
        }

        /// <summary>下划线链接：外观�?IMGUI 后端一致（玫红 / hover 变白），点击打开 url�?/summary>
        private void BuildLink(ImlElement element, Transform parent)
        {
            var text = ResolveAttributeValue(element, "text");
            var url = ResolveAttributeValue(element, "url");
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(url)) return;

            var go = new GameObject("Link", typeof(RectTransform));
            var img = go.AddComponent<Image>();
            img.sprite = FlatSprite;
            img.color = new Color(0f, 0f, 0f, 0f);
            img.raycastTarget = true;

            var le = go.AddComponent<LayoutElement>();
            if (float.TryParse(element.GetString("width"), out var w) && w > 0)
            {
                le.preferredWidth = w;
                le.minWidth = w;
            }
            le.minHeight = S(20);
            le.preferredHeight = S(20);

            var btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            var colors = btn.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = MultiplyColor(Color.white, 1.6f);
            colors.pressedColor = MultiplyColor(Color.white, 0.85f);
            colors.fadeDuration = 0.06f;
            btn.colors = colors;
            btn.onClick.AddListener(Capture(() =>
            {
                try { Application.OpenURL(url); }
                catch (Exception ex) { Debug.LogWarning($"[Iris.Iml] Failed to open url '{url}': {ex.Message}"); }
                HandleElementEvents(element);
            }));

            var txtGo = new GameObject("Text", typeof(RectTransform));
            var txtRect = txtGo.GetComponent<RectTransform>();
            txtRect.anchorMin = Vector2.zero;
            txtRect.anchorMax = Vector2.one;
            txtRect.offsetMin = Vector2.zero;
            txtRect.offsetMax = Vector2.zero;
            var txt = txtGo.AddComponent<Text>();
            // Unity's legacy rich text has no <u> tag (it would be printed literally), so
            // the underline is a separate 1px element below the label.
            txt.supportRichText = true;
            txt.text = text;
            txt.alignment = ParseTextAlign(GetEffectiveStyle(element));
            txt.font = ImlFonts.For(txt.text);
            txt.fontSize = StyleInt(GetEffectiveStyle(element), "fontSize", 14);
            txt.color = StyleColorOr(GetEffectiveStyle(element), "color", new Color(0.851f, 0.451f, 0.647f));
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txtGo.transform.SetParent(go.transform, false);

            var underlineGo = new GameObject("Underline", typeof(RectTransform));
            var underlineImg = underlineGo.AddComponent<Image>();
            underlineImg.sprite = FlatSprite;
            underlineImg.color = txt.color;
            underlineImg.raycastTarget = false;
            underlineImg.useGUILayout = false;
            var underlineRect = underlineGo.GetComponent<RectTransform>();
            underlineRect.anchorMin = new Vector2(0f, 0f);
            underlineRect.anchorMax = new Vector2(1f, 0f);
            underlineRect.pivot = new Vector2(0.5f, 0f);
            underlineRect.sizeDelta = new Vector2(0f, Mathf.Max(1f, S(1)));
            underlineRect.anchoredPosition = Vector2.zero;
            underlineGo.transform.SetParent(go.transform, false);

            // Auto-size like a button: with no preferred width the Link collapses to 0
            // inside a row (the <Fill/> before it takes all the slack) and its label
            // overflows off the panel.
            if (le.preferredWidth <= 0f)
            {
                float linkWidth = Mathf.Max(txt.preferredWidth + 4f, 24f);
                le.preferredWidth = linkWidth;
                le.minWidth = linkWidth;
            }

            go.transform.SetParent(parent, false);
        }

        // ---- Switch ----

        private void BuildSwitch(ImlElement element, Transform parent)
        {
            var text = ResolveAttributeValue(element, "text");
            var valueBinding = element.GetExpression("value");
            var onChanged = element.GetString("on-changed");
            var style = GetEffectiveStyle(element);

            var go = new GameObject("Switch", typeof(RectTransform));

            var currentValue = ReadBool(valueBinding);
            var trackW = Mathf.Max(StyleInt(style, "switchWidth", 40), 8);
            var trackH = Mathf.Max(StyleInt(style, "switchHeight", 22), 8);

            var onColor = StyleColorOr(style, "switchOn", new Color(0xD9 / 255f, 0x73 / 255f, 0xA5 / 255f));
            var offColor = StyleColorOr(style, "switchOff", new Color(0x31 / 255f, 0x33 / 255f, 0x38 / 255f));
            var knobColor = StyleColorOr(style, "knobColor", Color.white);

            // Bake track + knob into one sprite, exactly like the IMGUI backend
            // (GuiTextureFactory.GetPill). A separate knob Image over a stretched
            // 9-slice cap made the capsule look lopsided and clipped.
            var track = new GameObject("Track", typeof(RectTransform));
            var trackImg = track.AddComponent<Image>();
            trackImg.sprite = SwitchSprite(currentValue, trackW, trackH, onColor, offColor, knobColor);
            trackImg.type = Image.Type.Simple; // exact-size texture, never stretched
            trackImg.raycastTarget = true;
            trackImg.useGUILayout = false;

            var trackRect = track.GetComponent<RectTransform>();
            trackRect.sizeDelta = new Vector2(trackW, trackH);
            trackRect.anchorMin = new Vector2(1f, 0.5f);
            trackRect.anchorMax = new Vector2(1f, 0.5f);
            trackRect.pivot = new Vector2(1f, 0.5f);
            trackRect.anchoredPosition = Vector2.zero;

            void ApplyKnob(bool on)
            {
                trackImg.sprite = SwitchSprite(on, trackW, trackH, onColor, offColor, knobColor);
            }

            track.transform.SetParent(go.transform, false);

            var le = go.AddComponent<LayoutElement>();
            le.preferredWidth = trackW;
            le.minWidth = trackW;
            le.preferredHeight = trackH;
            le.minHeight = trackH;

            var tog = go.AddComponent<Toggle>();
            tog.targetGraphic = trackImg;
            // Colours are baked into the sprites, so the default ColorTint would multiply
            // them with UGUI's stock blue/grey checked colours.
            tog.transition = Selectable.Transition.None;
            var toggleColors = tog.colors;
            toggleColors.normalColor = Color.white;
            toggleColors.highlightedColor = Color.white;
            toggleColors.pressedColor = Color.white;
            toggleColors.selectedColor = Color.white;
            toggleColors.disabledColor = Color.white;
            tog.colors = toggleColors;
            tog.isOn = currentValue;
            tog.interactable = true;

            var suppress = true;
            tog.onValueChanged.AddListener(Capture<bool>(val =>
            {
                ApplyKnob(val);
                if (suppress) return;
                if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, val);
                if (!string.IsNullOrEmpty(onChanged)) ScheduleEffect(() => InvokeHandler(onChanged, val));
            }));
            suppress = false;

            go.transform.SetParent(parent, false);

            if (!string.IsNullOrEmpty(text)) BuildRowLabel(element, text, go.transform, style, trackW);
        }

        /// <summary>Whole switch (track + knob) as one sprite, matching the IMGUI renderer.</summary>
        private static readonly Dictionary<string, Sprite> _switchSpriteCache = new();

        private static Sprite SwitchSprite(
            bool on, int width, int height, Color onColor, Color offColor, Color knobColor)
        {
            var key = $"{on}|{width}x{height}|{onColor.ToHex()}|{offColor.ToHex()}|{knobColor.ToHex()}";
            if (_switchSpriteCache.TryGetValue(key, out var cached)) return cached;

            var tex = GuiTextureFactory.GetPill(
                width, height,
                on ? onColor : offColor,
                knobColor,
                on ? 1f : 0f);
            var sprite = ToSprite(tex, 0, "IrisSwitch_" + key);
            _switchSpriteCache[key] = sprite;
            return sprite;
        }

        // ---- Checkbox ----

        private void BuildCheckbox(ImlElement element, Transform parent)
        {
            var text = ResolveAttributeValue(element, "text");
            var valueBinding = element.GetExpression("value");
            var onChanged = element.GetString("on-changed");
            var style = GetEffectiveStyle(element);

            var currentValue = ReadBool(valueBinding);

            var go = new GameObject("Checkbox", typeof(RectTransform));
            var size = Mathf.Max(StyleInt(style, "size", 22), 8);
            var radius = StyleInt(style, "radius", 4);

            var box = new GameObject("Box", typeof(RectTransform));
            var boxImg = box.AddComponent<Image>();
            boxImg.raycastTarget = true;
            boxImg.useGUILayout = false;
            var boxRect = box.GetComponent<RectTransform>();
            boxRect.sizeDelta = new Vector2(size, size);

            var offBg = StyleColorOr(style, "background", new Color(0x31 / 255f, 0x33 / 255f, 0x38 / 255f));
            var borderColor = StyleColorOr(style, "borderColor", new Color(0x49 / 255f, 0x4F / 255f, 0x5C / 255f));
            var borderWidth = Mathf.Max(StyleInt(style, "borderWidth", 1), 0);
            var onBg = StyleColorOr(style, "checkBg", new Color(0xD9 / 255f, 0x73 / 255f, 0xA5 / 255f));
            var checkColor = StyleColorOr(style, "checkColor", Color.white);

            void ApplyBox(bool on)
            {
                int texSize = Mathf.Max(2 * radius + 2, 16);
                var tex = GuiTextureFactory.GetRoundedRect(
                    texSize, texSize, radius,
                    on ? onBg : offBg,
                    borderColor,
                    on ? 0 : borderWidth);
                boxImg.sprite = ToSprite(tex, radius, $"IrisCheck_{tex.GetInstanceID()}");
                boxImg.type = Image.Type.Sliced;
                boxImg.color = Color.white;
            }
            ApplyBox(currentValue);

            var mark = new GameObject("Checkmark", typeof(RectTransform));
            var markImg = mark.AddComponent<Image>();
            markImg.sprite = CheckmarkSprite((int)size, checkColor);
            markImg.raycastTarget = false;
            markImg.useGUILayout = false;
            markImg.color = Color.white;
            var markRect = mark.GetComponent<RectTransform>();
            markRect.anchorMin = Vector2.zero;
            markRect.anchorMax = Vector2.one;
            markRect.offsetMin = Vector2.zero;
            markRect.offsetMax = Vector2.zero;
            mark.transform.SetParent(box.transform, false);
            mark.SetActive(currentValue);

            box.transform.SetParent(go.transform, false);

            var le = go.AddComponent<LayoutElement>();
            le.preferredWidth = size;
            le.minWidth = size;
            le.preferredHeight = size;
            le.minHeight = size;

            var tog = go.AddComponent<Toggle>();
            tog.targetGraphic = boxImg;
            // The box/mark textures are recoloured by hand, so keep the stock
            // ColorTint out of the way.
            tog.transition = Selectable.Transition.None;
            var boxColors = tog.colors;
            boxColors.normalColor = Color.white;
            boxColors.highlightedColor = Color.white;
            boxColors.pressedColor = Color.white;
            boxColors.selectedColor = Color.white;
            tog.colors = boxColors;
            tog.isOn = currentValue;

            var suppress = true;
            tog.onValueChanged.AddListener(Capture<bool>(val =>
            {
                ApplyBox(val);
                mark.SetActive(val);
                if (suppress) return;
                if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, val);
                if (!string.IsNullOrEmpty(onChanged)) ScheduleEffect(() => InvokeHandler(onChanged, val));
            }));
            suppress = false;

            go.transform.SetParent(parent, false);

            if (!string.IsNullOrEmpty(text)) BuildRowLabel(element, text, go.transform, style, size);
        }

        /// <summary>
        /// Label rendered next to a control (Switch/Checkbox with text="�?). The IMGUI
        /// backend stacked label-then-control; here the control owns the element box and
        /// the label is anchored to its left, which keeps the row a single layout entry.
        /// </summary>
        private void BuildRowLabel(ImlElement element, string text, Transform control, ImlStyle style, float controlWidth)
        {
            var labelGo = new GameObject("Label", typeof(RectTransform));
            var lbl = labelGo.AddComponent<Text>();
            lbl.text = text;
            lbl.font = ImlFonts.For(text);
            lbl.supportRichText = true;
            lbl.alignment = ParseTextAlign(style);
            lbl.fontSize = Mathf.Max(StyleInt(style, "fontSize", 14), 8);
            lbl.color = StyleColorOr(style, "color", new Color(0xE9 / 255f, 0xEC / 255f, 0xEF / 255f));
            lbl.horizontalOverflow = HorizontalWrapMode.Wrap;
            lbl.verticalOverflow = VerticalWrapMode.Overflow;
            lbl.raycastTarget = false;

            var rect = labelGo.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 0f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 0.5f);
            rect.sizeDelta = new Vector2(0f, 0f);
            rect.anchoredPosition = new Vector2(-controlWidth - 8f, 0f);
            labelGo.transform.SetParent(control, false);
        }

        // ---- Slider ----

        private void BuildSlider(ImlElement element, Transform parent)
        {
            var valueBinding = element.GetExpression("value");
            var minStr = element.GetString("min");
            var maxStr = element.GetString("max");
            var stepStr = element.GetString("step");
            var showValueStr = element.GetString("showValue");
            var onChanged = element.GetString("on-changed");
            var style = GetEffectiveStyle(element);

            float min = float.TryParse(minStr, out var mn) ? mn : 0f;
            float max = float.TryParse(maxStr, out var mx) ? mx : 100f;
            if (max < min) (min, max) = (max, min);
            float step = float.TryParse(stepStr, out var st) ? st : 0f;

            float currentValue = min;
            if (!string.IsNullOrEmpty(valueBinding))
            {
                try { currentValue = Convert.ToSingle(_evaluator.Evaluate(valueBinding)); }
                catch { currentValue = min; }
            }
            currentValue = Mathf.Clamp(currentValue, min, max);
            if (step > 0f) currentValue = Snap(currentValue, min, step);

            bool isInt = step >= 1f || (currentValue == Mathf.Round(currentValue) && max > 1);
            string Format(float v) => isInt ? v.ToString("F0") : v.ToString("F2");

            // Row: [track][optional editable value]
            var row = new GameObject("Slider", typeof(RectTransform));
            var hlg = row.AddComponent<HorizontalLayoutGroup>();
            // Do NOT force-expand: that marks every child flexible, so the value box would
            // grow with the track. Only the track carries flexibleWidth = 1.
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;
            hlg.spacing = S(SiblingSpacing);
            // Nested layout groups report no preferred size on their own; without a
            // fitter the surrounding vertical layout would collapse this row.
            var rowLe = row.AddComponent<LayoutElement>();
            rowLe.minHeight = Mathf.Max(StyleInt(style, "height", 24), 16);
            // A slider inside an <HBox> row must absorb the leftover width; without this
            // it falls back to its preferred width (~the value box) and the track ends
            // long before the row does.
            rowLe.flexibleWidth = 1f;
            rowLe.minWidth = S(120);
            var rowCsf = row.AddComponent<ContentSizeFitter>();
            rowCsf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            rowCsf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var trackGo = new GameObject("Track", typeof(RectTransform));
            var sl = trackGo.AddComponent<Slider>();

            // ---- visuals ----
            // Thin pill track + pill fill + ringed round knob, all on the theme's metrics.
            float trackThickness = Mathf.Max(S(6), 3f);
            float knobWidth = Mathf.Max(S(16), 8f);
            int trackRadius = Mathf.Max(Mathf.RoundToInt(trackThickness / 2f), 1);
            int knobRadius = Mathf.RoundToInt(knobWidth);

            var bg = new GameObject("Background", typeof(RectTransform));
            var bgImg = bg.AddComponent<Image>();
            bgImg.sprite = GetRoundedSprite(trackRadius);
            bgImg.type = Image.Type.Sliced;
            bgImg.color = StyleColorOr(style, "background", new Color(0.22f, 0.23f, 0.25f, 1f));
            bgImg.raycastTarget = true;
            bgImg.useGUILayout = false;
            var bgRectT = bg.GetComponent<RectTransform>();
            bgRectT.anchorMin = new Vector2(0f, 0.5f);
            bgRectT.anchorMax = new Vector2(1f, 0.5f);
            bgRectT.pivot = new Vector2(0.5f, 0.5f);
            bgRectT.sizeDelta = new Vector2(0f, trackThickness);
            bgRectT.anchoredPosition = Vector2.zero;
            bg.transform.SetParent(trackGo.transform, false);

            // The fill spans the FULL track: at any value its end lands within half a knob of
            // the knob centre, so the opaque knob covers it. Insetting the fill area (as
            // the handle area needs) left a grey gap at the left end.
            var fillArea = new GameObject("Fill Area", typeof(RectTransform));
            var fillAreaRect = fillArea.GetComponent<RectTransform>();
            fillAreaRect.anchorMin = new Vector2(0f, 0.5f);
            fillAreaRect.anchorMax = new Vector2(1f, 0.5f);
            fillAreaRect.pivot = new Vector2(0.5f, 0.5f);
            fillAreaRect.sizeDelta = new Vector2(0f, trackThickness);
            fillAreaRect.anchoredPosition = Vector2.zero;
            fillArea.transform.SetParent(trackGo.transform, false);

            var fill = new GameObject("Fill", typeof(RectTransform));
            var fillImg = fill.AddComponent<Image>();
            fillImg.sprite = GetRoundedSprite(trackRadius);
            fillImg.type = Image.Type.Sliced;
            fillImg.color = StyleColorOr(style, "fillColor", new Color(0xD9 / 255f, 0x73 / 255f, 0xA5 / 255f));
            fillImg.raycastTarget = false;
            fillImg.useGUILayout = false;
            var fillRect = fill.GetComponent<RectTransform>();
            fillRect.anchorMin = Vector2.zero;
            fillRect.anchorMax = Vector2.one;
            fillRect.offsetMin = Vector2.zero;
            fillRect.offsetMax = Vector2.zero;
            fill.transform.SetParent(fillArea.transform, false);

            var handleArea = new GameObject("Handle Slide Area", typeof(RectTransform));
            var handleAreaRect = handleArea.GetComponent<RectTransform>();
            handleAreaRect.anchorMin = new Vector2(0f, 0.5f);
            handleAreaRect.anchorMax = new Vector2(1f, 0.5f);
            handleAreaRect.pivot = new Vector2(0.5f, 0.5f);
            handleAreaRect.sizeDelta = new Vector2(-knobWidth, knobWidth);
            handleAreaRect.anchoredPosition = Vector2.zero;
            handleArea.transform.SetParent(trackGo.transform, false);

            var handle = new GameObject("Handle", typeof(RectTransform));
            var handleImg = handle.AddComponent<Image>();
            // White disc with a faint dark ring so it reads as a knob on the pink fill.
            handleImg.sprite = ToSprite(
                GuiTextureFactory.GetCircle(knobRadius, Color.white, new Color(0f, 0f, 0f, 0.30f), 1),
                0, $"IrisSliderKnob_{knobRadius}");
            handleImg.type = Image.Type.Simple;
            handleImg.preserveAspect = true;
            handleImg.color = StyleColorOr(style, "handleColor", Color.white);
            handleImg.raycastTarget = true;
            handleImg.useGUILayout = false;
            var handleRect = handle.GetComponent<RectTransform>();
            handleRect.anchorMin = new Vector2(0f, 0.5f);
            handleRect.anchorMax = new Vector2(0f, 0.5f);
            handleRect.pivot = new Vector2(0.5f, 0.5f);
            handleRect.sizeDelta = new Vector2(knobWidth, knobWidth);
            handle.transform.SetParent(handleArea.transform, false);

            sl.handleRect = handleRect;
            sl.fillRect = fillRect;
            sl.targetGraphic = handleImg;
            sl.direction = Slider.Direction.LeftToRight;
            sl.minValue = min;
            sl.maxValue = max;
            sl.wholeNumbers = false;
            sl.value = currentValue;

            var trackLe = trackGo.AddComponent<LayoutElement>();
            trackLe.minHeight = Mathf.Max(StyleInt(style, "height", 24), 16);
            trackLe.flexibleWidth = 1;
            trackGo.transform.SetParent(row.transform, false);

            InputField valueInput = null;
            if (showValueStr == "true")
            {
                var valGo = new GameObject("ValueField", typeof(RectTransform));
                var valGuard = valGo.AddComponent<SuppressOnDestroy>();
                valGuard.FieldId = "slider:" + valueBinding;
                // The field background lives on the InputField object itself: it is the
                // raycast target for the whole box, so a click anywhere in it focuses the
                // field (a child image only worked where it was hit and fought the
                // sibling order with the text).
                var valBgImg = valGo.AddComponent<Image>();
                int valRadius = Mathf.Max(S(6), 3);
                int valTexSize = Mathf.Max(2 * valRadius + 2, 12);
                var valTex = GuiTextureFactory.GetRoundedRect(
                    valTexSize, valTexSize, valRadius,
                    new Color(0x15 / 255f, 0x17 / 255f, 0x19 / 255f),
                    new Color(0x22 / 255f, 0x23 / 255f, 0x26 / 255f),
                    1);
                valBgImg.sprite = ToSprite(valTex, valRadius, $"IrisSliderValueBg_{valTexSize}");
                valBgImg.type = Image.Type.Sliced;
                valBgImg.color = Color.white;
                valBgImg.raycastTarget = true;

                var input = valGo.AddComponent<InputField>();
                input.targetGraphic = valBgImg;

                var valTextGo = new GameObject("Text", typeof(RectTransform));
                var valTextC = valTextGo.AddComponent<Text>();
                valTextC.font = ImlFonts.For(Format(currentValue));
                valTextC.fontSize = Mathf.Max(StyleInt(style, "fontSize", 12), 8);
                valTextC.color = StyleColorOr(style, "color", Color.white);
                valTextC.alignment = TextAnchor.MiddleRight;
                valTextC.supportRichText = false;
                valTextC.raycastTarget = false;
                valTextGo.transform.SetParent(valGo.transform, false);
                var valTextRect = valTextGo.GetComponent<RectTransform>();
                valTextRect.anchorMin = Vector2.zero;
                valTextRect.anchorMax = Vector2.one;
                valTextRect.offsetMin = new Vector2(S(6), 0f);
                valTextRect.offsetMax = new Vector2(-S(6), 0f);

                input.textComponent = valTextC;
                input.text = Format(currentValue);
                input.lineType = InputField.LineType.SingleLine;
                input.contentType = InputField.ContentType.DecimalNumber;

                input.onValueChanged.AddListener(s =>
                {
                    if (valGuard.Suppressed) return;
                    if (updatingValueField) return;
                    if (!TryParseSliderValue(s, min, max, step, out var parsed)) return;
                    if (Mathf.Abs(parsed - sl.value) > 0.0001f) sl.value = parsed;
                });
                input.onEndEdit.AddListener(s =>
                {
                    if (valGuard.Suppressed) return;
                    updatingValueField = false;
                    if (!TryParseSliderValue(s, min, max, step, out var parsed)) return;
                    sl.value = parsed;
                    WriteSliderValue(Format(parsed));
                });

                var valLe = valGo.AddComponent<LayoutElement>();
                valLe.preferredWidth = S(56);
                valLe.minWidth = S(56);
                valLe.preferredHeight = S(24);
                valLe.minHeight = S(24);
                valLe.flexibleWidth = 0f; // fixed-width value box next to the flexible track
                valGo.transform.SetParent(row.transform, false);
                valueInput = input;
            }

            var suppress = true;
            sl.onValueChanged.AddListener(Capture<float>(val =>
            {
                MarkContinuousInput();
                var snapped = step > 0f ? Snap(val, min, step) : val;
                WriteSliderValue(Format(snapped));
                if (suppress) return;
                if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, snapped);
                if (!string.IsNullOrEmpty(onChanged)) ScheduleEffect(() => InvokeHandler(onChanged, snapped));
            }));
            suppress = false;

            row.transform.SetParent(parent, false);

            void WriteSliderValue(string formatted)
            {
                if (valueInput == null) return;
                updatingValueField = true;
                valueInput.text = formatted;
                updatingValueField = false;
            }
        }

        private bool updatingValueField;

        private static bool TryParseSliderValue(string text, float min, float max, float step, out float value)
        {
            value = 0f;
            if (string.IsNullOrEmpty(text)) return false;
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return false;
            parsed = Mathf.Clamp(parsed, min, max);
            if (step > 0f) parsed = Snap(parsed, min, step);
            value = parsed;
            return true;
        }

        private static float Snap(float value, float min, float step)
        {
            if (step <= 0f) return value;
            return min + Mathf.Round((value - min) / step) * step;
        }

        // ---- TextField / TextArea ----

        private void BuildTextField(ImlElement element, Transform parent, bool multiLine)
        {
            var valueBinding = element.GetExpression("value");
            var onSubmit = element.GetString("on-text-submit");
            var onChanged = element.GetString("on-changed");
            var style = GetEffectiveStyle(element);

            // hint may be a {expr} (e.g. localize('��')), which GetString cannot read.
            var hintText = ResolveAttributeValue(element, "hint");

            string currentValue = "";
            if (!string.IsNullOrEmpty(valueBinding))
            {
                try { currentValue = _evaluator.Evaluate(valueBinding)?.ToString() ?? ""; }
                catch { currentValue = ""; }
            }

            string fieldId = "field:" + (string.IsNullOrEmpty(valueBinding) ? element.SourceLine.ToString() : valueBinding);
            if (_preservedField != null && _preservedFieldId == fieldId)
            {
                var reusedGo = _preservedField;
                _preservedField = null;
                _preservedFieldId = null;
                reusedGo.transform.SetParent(parent, false);

                var reusedGuard = reusedGo.GetComponent<SuppressOnDestroy>();
                var reusedInput = reusedGo.GetComponent<InputField>();
                if (reusedInput != null && !string.Equals(reusedInput.text, currentValue, StringComparison.Ordinal))
                {
                    if (reusedGuard != null) reusedGuard.Suppressed = true;
                    try { reusedInput.text = currentValue; }
                    finally { if (reusedGuard != null) reusedGuard.Suppressed = false; }
                }

                var reusedPh = reusedGo.transform.Find("Placeholder")?.GetComponent<Text>();
                if (reusedPh != null)
                {
                    reusedPh.text = hintText ?? "";
                    reusedPh.gameObject.SetActive((reusedInput?.text ?? "").Length == 0);
                }

                if (reusedInput != null)
                {
                    reusedInput.onValueChanged.RemoveAllListeners();
                    reusedInput.onValueChanged.AddListener(Capture<string>(val =>
                    {
                        if (reusedGuard != null && reusedGuard.Suppressed) return;
                        MarkContinuousInput();
                        if (reusedPh != null) reusedPh.gameObject.SetActive(val.Length == 0);
                        if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, val);
                        if (!string.IsNullOrEmpty(onChanged)) ScheduleEffect(() => InvokeHandler(onChanged, val));
                    }));

                    reusedInput.onEndEdit.RemoveAllListeners();
                    reusedInput.onEndEdit.AddListener(Capture<string>(val =>
                    {
                        if (reusedGuard != null && reusedGuard.Suppressed) return;
                        if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, val);
                        if (!string.IsNullOrEmpty(onSubmit)) ScheduleEffect(() => InvokeHandler(onSubmit, val));
                    }));
                }

                return;
            }

            var go = new GameObject(TextFieldName(valueBinding), typeof(RectTransform));
            var guard = go.AddComponent<SuppressOnDestroy>();
            guard.FieldId = fieldId;
            var img = go.AddComponent<Image>();
            img.raycastTarget = true;

            int radius = StyleInt(style, "radius", 8);
            var bgColor = StyleColorOr(style, "background", new Color(0x15 / 255f, 0x17 / 255f, 0x19 / 255f));
            var borderColor = StyleColorOr(style, "borderColor", new Color(0x22 / 255f, 0x23 / 255f, 0x26 / 255f));
            var focusColor = StyleColorOr(style, "focusBorder", new Color(0xD9 / 255f, 0x73 / 255f, 0xA5 / 255f));
            var borderWidth = Mathf.Max(StyleInt(style, "borderWidth", 1), 0);

            Sprite MakeBg(Color border)
            {
                int texSize = Mathf.Max(2 * radius + 2, 16);
                var tex = GuiTextureFactory.GetRoundedRect(texSize, texSize, radius, bgColor, border, borderWidth);
                return ToSprite(tex, radius, $"IrisField_{tex.GetInstanceID()}");
            }
            img.sprite = MakeBg(borderColor);
            img.type = Image.Type.Sliced;

            var input = go.AddComponent<InputField>();
            input.lineType = multiLine ? InputField.LineType.MultiLineNewline : InputField.LineType.SingleLine;

            var paddingStr = StyleString(style, "padding");
            var padding = string.IsNullOrEmpty(paddingStr)
                ? new RectOffset(6, 6, 4, 4)
                : ParseOffsets(paddingStr);

            var textGo = new GameObject("Text", typeof(RectTransform));
            var textRect = textGo.GetComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(padding.left, padding.bottom);
            textRect.offsetMax = new Vector2(-padding.right, -padding.top);
            var txt = textGo.AddComponent<Text>();
            txt.font = ImlFonts.For(txt.text);
            txt.fontSize = Mathf.Max(StyleInt(style, "fontSize", 14), 8);
            txt.color = StyleColorOr(style, "color", new Color(0xE9 / 255f, 0xEC / 255f, 0xEF / 255f));
            txt.supportRichText = false;
            txt.alignment = multiLine ? TextAnchor.UpperLeft : TextAnchor.MiddleLeft;
            textGo.transform.SetParent(go.transform, false);

            input.textComponent = txt;
            input.text = currentValue;

            // Placeholder overlay: only visible while the field is empty.
            Text placeholder = null;
            if (!string.IsNullOrEmpty(hintText))
            {
                var phGo = new GameObject("Placeholder", typeof(RectTransform));
                var phRect = phGo.GetComponent<RectTransform>();
                phRect.anchorMin = Vector2.zero;
                phRect.anchorMax = Vector2.one;
                phRect.offsetMin = textRect.offsetMin;
                phRect.offsetMax = textRect.offsetMax;
                var ph = phGo.AddComponent<Text>();
                ph.text = hintText;
                ph.font = ImlFonts.For(hintText);
                ph.fontSize = Mathf.Max(StyleInt(style, "fontSize", 14), 8);
                ph.color = StyleColorOr(style, "hintColor", new Color(0x6B / 255f, 0x70 / 255f, 0x75 / 255f));
                ph.supportRichText = false;
                ph.alignment = multiLine ? TextAnchor.UpperLeft : TextAnchor.MiddleLeft;
                ph.raycastTarget = false;
                phGo.transform.SetParent(go.transform, false);
                placeholder = ph;
                placeholder.gameObject.SetActive(currentValue.Length == 0);
            }

            var le = go.AddComponent<LayoutElement>();
            int fixedWidth = 0;
            if (int.TryParse(ResolveAttributeValue(element, "width"), out var wAttr) && wAttr > 0)
            {
                fixedWidth = wAttr;
                le.preferredWidth = wAttr;
                le.minWidth = wAttr;
                le.flexibleWidth = 0;
            }
            else if (StyleFloat(style, "width", -1f) > 0)
            {
                le.preferredWidth = StyleFloat(style, "width");
                le.minWidth = le.preferredWidth;
            }
            else
            {
                le.flexibleWidth = 1;
            }

            int lines = 0;
            if (multiLine)
            {
                lines = int.TryParse(ResolveAttributeValue(element, "lines"), out var l) && l > 0 ? l : 3;
            }
            if (multiLine)
            {
                int height = Mathf.Max(StyleInt(style, "height", lines * 20), lines * 20);
                le.preferredHeight = height;
                le.minHeight = height;
                le.flexibleHeight = 0;
            }
            else
            {
                int height = Mathf.Max(StyleInt(style, "height", 32), 20);
                le.preferredHeight = height;
                le.minHeight = height;
                le.flexibleHeight = 0;
            }

            // Focus tint: swap the border sprite while the field owns the selection.
            go.AddComponent<FocusTintRelay>().Init(img, MakeBg(focusColor), MakeBg(borderColor));

            input.onValueChanged.AddListener(Capture<string>(val =>
            {
                if (guard.Suppressed) return; // fired by teardown, not by the user
                MarkContinuousInput();
                if (placeholder != null) placeholder.gameObject.SetActive(val.Length == 0);
                if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, val);
                if (!string.IsNullOrEmpty(onChanged)) ScheduleEffect(() => InvokeHandler(onChanged, val));
            }));

            input.onEndEdit.AddListener(Capture<string>(val =>
            {
                if (guard.Suppressed) return; // fired by teardown, not by the user
                // Two-way binding: write the value back to the data context BEFORE the
                // on-text-submit handler runs. Without this, handlers like
                // Settings.OnJudgeTextChanged can only call Save() �?they never see the
                // new value, so the bound CLR field stays stale and gets serialized back
                // to disk unchanged.
                if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, val);
                if (!string.IsNullOrEmpty(onSubmit)) ScheduleEffect(() => InvokeHandler(onSubmit, val));
            }));

            go.transform.SetParent(parent, false);
        }

        private bool _layoutDumped;

        /// <summary>
        /// One-shot diagnostic: dumps the host chain (slot �?wrapper �?first rows) with
        /// resolved sizes. UGUI fails silently when a link in the measuring chain has no
        /// ILayoutElement, and the log is the only way to see which one.
        /// </summary>
        private static string DescribeChain(Transform leaf)
        {
            var sb = new System.Text.StringBuilder();
            var chain = new List<Transform>();
            for (var t = leaf; t != null && chain.Count < 8; t = t.parent) chain.Add(t);
            chain.Reverse();
            foreach (var t in chain) sb.AppendLine("  " + Describe(t));

            var rows = leaf.childCount > 0 ? leaf.GetChild(0) : null;
            if (rows != null)
            {
                sb.AppendLine("    first row tree:");
                for (int i = 0; i < rows.childCount && i < 8; i++)
                    sb.AppendLine("      " + Describe(rows.GetChild(i)));
            }
            return sb.ToString();
        }

        private static string Describe(Transform t)
        {
            var rt = t as RectTransform;
            if (rt == null) return $"{t.name} (not a RectTransform)";
            var components = new List<string>();
            if (t.GetComponent<ILayoutElement>() != null) components.Add("layout");
            if (t.GetComponent<ContentSizeFitter>() != null) components.Add("fitter");
            var group = t.GetComponent<HorizontalOrVerticalLayoutGroup>();
            if (group != null)
            {
                components.Add(group is HorizontalLayoutGroup ? "hgroup" : "vgroup");
                components.Add($"ctrlW={group.childControlWidth}");
                components.Add($"ctrlH={group.childControlHeight}");
            }
            return $"{t.name,-16} {rt.rect.width,7:F0}x{rt.rect.height,-7:F0} " +
                   $"anchors {rt.anchorMin}-{rt.anchorMax} active={t.gameObject.activeInHierarchy} [{string.Join(",", components)}]";
        }

        /// <summary>
        /// Stable GameObject name for a text field, derived from its binding. Hosts that
        /// rebuild on every change use it to re-focus (and restore the caret of) the
        /// field the user is typing in.
        /// </summary>
        public static string TextFieldName(string valueBinding)
            => string.IsNullOrEmpty(valueBinding) ? "IridiumField" : "IridiumField:" + valueBinding;

        // ---- ScrollView ----

        private void BuildScrollView(ImlElement element, Transform parent)
        {
            var scrollPositionKey = element.GetString("scrollPosition") ?? "_scrollPos";
            var style = GetEffectiveStyle(element);

            var go = new GameObject("ScrollView", typeof(RectTransform));
            var sr = go.AddComponent<ScrollRect>();

            var vpGo = new GameObject("Viewport", typeof(RectTransform));
            var vpImg = vpGo.AddComponent<Image>();
            vpImg.color = StyleColor(style, "viewportBackground", out var vpColor) ? vpColor : new Color(1f, 1f, 1f, 0.003f);
            vpImg.raycastTarget = true;
            var mask = vpGo.AddComponent<Mask>();
            mask.showMaskGraphic = false;
            var vpRect = vpGo.GetComponent<RectTransform>();
            vpRect.anchorMin = Vector2.zero;
            vpRect.anchorMax = Vector2.one;
            vpRect.sizeDelta = Vector2.zero;
            vpRect.anchoredPosition = Vector2.zero;
            vpGo.transform.SetParent(go.transform, false);
            sr.viewport = vpRect;

            // Content grows downwards from the top edge; the scroll offset comes from
            // ScrollRect itself, so no manual height bookkeeping is needed.
            var contentGo = new GameObject("Content", typeof(RectTransform));
            var contentRect = contentGo.GetComponent<RectTransform>();
            contentRect.anchorMin = new Vector2(0f, 1f);
            contentRect.anchorMax = new Vector2(1f, 1f);
            contentRect.pivot = new Vector2(0.5f, 1f);
            contentRect.anchoredPosition = Vector2.zero;
            contentRect.sizeDelta = Vector2.zero;
            var contentLayout = contentGo.AddComponent<VerticalLayoutGroup>();
            contentLayout.childForceExpandWidth = true;
            contentLayout.childForceExpandHeight = false;
            // The IMGUI engine inserted an 8px margin around every child, which also kept
            // content off the container edge. Without it row controls (switches, fields)
            // sat flush against the mask and looked clipped.
            int inset = Mathf.RoundToInt(S(8));
            contentLayout.padding = new RectOffset(inset, inset, 0, inset);
            contentLayout.spacing = 0;
            var csf = contentGo.AddComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            contentGo.transform.SetParent(vpGo.transform, false);
            sr.content = contentRect;

            if (style.Setters.ContainsKey("background") || StyleInt(style, "radius") > 0)
            {
                var bgImg = go.AddComponent<Image>();
                ApplyBackgroundStyle(bgImg, style);
            }

            var le = go.AddComponent<LayoutElement>();
            int height = 0;
            if (int.TryParse(ResolveAttributeValue(element, "height"), out var hAttr) && hAttr > 0) height = hAttr;
            else if (StyleInt(style, "height", 0) > 0) height = StyleInt(style, "height");
            if (height > 0)
            {
                le.preferredHeight = height;
                le.minHeight = height;
                le.flexibleHeight = 0;
            }
            else
            {
                le.flexibleHeight = 1;
            }
            if (int.TryParse(ResolveAttributeValue(element, "width"), out var wAttr) && wAttr > 0)
            {
                le.preferredWidth = wAttr;
                le.minWidth = wAttr;
                le.flexibleWidth = 0;
            }

            // ---- Vertical scrollbar (theme styled) ----
            int barWidth = Mathf.Max(S(6), 4);
            int barGap = Mathf.Max(S(2), 1);
            // Reserve the strip on the right of the viewport so row controls never sit
            // underneath the bar.
            vpRect.offsetMax = new Vector2(-(barWidth + barGap), 0f);

            var barGo = new GameObject("Scrollbar", typeof(RectTransform));
            var barRect = barGo.GetComponent<RectTransform>();
            barRect.anchorMin = new Vector2(1f, 0f);
            barRect.anchorMax = new Vector2(1f, 1f);
            barRect.pivot = new Vector2(1f, 1f);
            barRect.sizeDelta = new Vector2(barWidth, 0f);
            barRect.anchoredPosition = Vector2.zero;

            var barTrack = barGo.AddComponent<Image>();
            barTrack.sprite = GetRoundedSprite(barWidth / 2);
            barTrack.type = Image.Type.Sliced;
            barTrack.color = StyleColorOr(style, "scrollbarTrack", new Color(1f, 1f, 1f, 0.07f));

            var slideAreaGo = new GameObject("Sliding Area", typeof(RectTransform));
            var slideAreaRect = slideAreaGo.GetComponent<RectTransform>();
            slideAreaRect.anchorMin = Vector2.zero;
            slideAreaRect.anchorMax = Vector2.one;
            slideAreaRect.offsetMin = Vector2.zero;
            slideAreaRect.offsetMax = Vector2.zero;
            slideAreaGo.transform.SetParent(barGo.transform, false);

            var handleGo = new GameObject("Handle", typeof(RectTransform));
            var handleRect2 = handleGo.GetComponent<RectTransform>();
            handleRect2.anchorMin = Vector2.zero;
            handleRect2.anchorMax = Vector2.one;
            handleRect2.offsetMin = Vector2.zero;
            handleRect2.offsetMax = Vector2.zero;
            var barHandle = handleGo.AddComponent<Image>();
            barHandle.sprite = GetRoundedSprite(barWidth / 2);
            barHandle.type = Image.Type.Sliced;
            barHandle.color = StyleColorOr(style, "scrollbarHandle", new Color(1f, 1f, 1f, 0.22f));
            handleGo.transform.SetParent(slideAreaGo.transform, false);

            var scrollbar = barGo.AddComponent<Scrollbar>();
            scrollbar.handleRect = handleRect2;
            scrollbar.targetGraphic = barHandle;
            scrollbar.direction = Scrollbar.Direction.BottomToTop;
            // Colours are baked into the sprites; keep UGUI's tint out of the way.
            scrollbar.transition = Selectable.Transition.None;
            var barColors = scrollbar.colors;
            barColors.normalColor = Color.white;
            barColors.highlightedColor = Color.white;
            barColors.pressedColor = Color.white;
            barColors.selectedColor = Color.white;
            scrollbar.colors = barColors;
            barGo.transform.SetParent(go.transform, false);

            sr.horizontal = false;
            sr.vertical = true;
            sr.movementType = ScrollRect.MovementType.Clamped;
            sr.scrollSensitivity = 30f;
            sr.inertia = false;
            sr.verticalScrollbar = scrollbar;
            sr.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
            sr.verticalScrollbarSpacing = 0f;

            // Keep the scroll offset across rebuilds, keyed by scrollPosition="�?.
            var relay = go.AddComponent<ScrollPositionRelay>();
            relay.Init(scrollPositionKey, sr);

            go.transform.SetParent(parent, false);

            foreach (var child in element.Children)
            {
                if (child is ImlElement e) BuildElement(e, contentGo.transform);
                else
                {
                    var text = GetChildText(child);
                    if (!string.IsNullOrEmpty(text)) BuildPlainText(text, contentGo.transform);
                }
            }

            // Restore the offset as soon as the content exists (see ApplyStored).
            relay.ApplyStored();
        }

        // ---- Misc elements ----

        private void BuildSpacer(ImlElement element, Transform parent)
        {
            var style = GetEffectiveStyle(element);
            var heightStr = ResolveAttributeValue(element, "height");
            var go = new GameObject("Spacer", typeof(RectTransform));
            var le = go.AddComponent<LayoutElement>();

            float h = 10f;
            if (float.TryParse(heightStr, out var parsed) && parsed > 0) h = parsed;
            else if (StyleFloat(style, "height", -1f) > 0) h = StyleFloat(style, "height");

            var parentLg = parent.GetComponent<HorizontalOrVerticalLayoutGroup>();
            if (parentLg is HorizontalLayoutGroup)
            {
                le.flexibleWidth = 1;
                if (h != 10f) le.preferredWidth = h;
            }
            else
            {
                le.preferredHeight = h;
                le.minHeight = h;
            }
            go.transform.SetParent(parent, false);
        }

        private void BuildSeparator(ImlElement element, Transform parent)
        {
            var style = GetEffectiveStyle(element);
            var go = new GameObject("Separator", typeof(RectTransform));
            var img = go.AddComponent<Image>();
            ApplyBackgroundStyle(img, style);
            img.color = StyleColorOr(style, "background", ImlTheme.Separator);

            var thickness = Mathf.Max(StyleInt(style, "height", 1), 1);
            if (int.TryParse(ResolveAttributeValue(element, "height"), out var hAttr) && hAttr > 0) thickness = hAttr;

            var le = go.AddComponent<LayoutElement>();
            le.preferredHeight = thickness;
            le.minHeight = thickness;
            le.flexibleWidth = 1;

            // Breathing room around the rule now comes from the container's sibling
            // spacing (8px, matching the IMGUI theme), so no extra spacers here.
            go.transform.SetParent(parent, false);
        }

        private GameObject BuildSpacerRaw(float height, Transform parent)
        {
            var go = new GameObject("Spacer", typeof(RectTransform));
            var le = go.AddComponent<LayoutElement>();
            le.preferredHeight = height;
            le.minHeight = height;
            go.transform.SetParent(parent, false);
            return go;
        }

        private void BuildIcon(ImlElement element, Transform parent)
        {
            // The IML spec allows attribute values like type="{iconType}" �?these are
            // expressions, not strings, so GetString (which only reads StringValue) would
            // return "" and the icon would always fall through to the default (gray "?").
            // Use ResolveAttributeValue so expressions are evaluated against the data context.
            var typeAttr = ResolveAttributeValue(element, "type");
            var style = NormalizeIconType(typeAttr);

            // Just a little larger than the label text (base font is 12): 16 keeps the info
            // bubble from dominating the row.
            float iconSize = S(16f);
            var go = new GameObject("Icon", typeof(RectTransform));
            var img = go.AddComponent<Image>();
            img.sprite = GetIconSprite(style);
            img.type = Image.Type.Simple;
            img.raycastTarget = false;
            img.color = Color.white;

            var le = go.AddComponent<LayoutElement>();
            float size = Mathf.Max(StyleFloat(GetEffectiveStyle(element), "size", iconSize), 8f);
            le.preferredWidth = size;
            le.preferredHeight = size;
            le.minWidth = size;
            le.minHeight = size;

            go.transform.SetParent(parent, false);

            // Icons carrying on-* handlers are clickable affordances (info bubbles, the
            // search clear button, �?.
            if (HasEventHandlers(element))
            {
                img.raycastTarget = true;
                var btn = go.AddComponent<Button>();
                btn.targetGraphic = img;
                btn.onClick.AddListener(Capture(() => HandleElementEvents(element)));
            }
        }

        private static string NormalizeIconType(string typeAttr)
        {
            return typeAttr?.ToLowerInvariant() switch
            {
                "information" or "info" or "informational" or "i" => "information",
                "success" or "succes" or "check" or "ok" => "success",
                "warning" or "warn" or "!" => "warning",
                "error" or "err" or "fail" or "x" => "error",
                "stop" or "block" or "square" => "stop",
                _ => "information",
            };
        }

        private void BuildArrowButton(ImlElement element, Transform parent)
        {
            var dir = (ResolveAttributeValue(element, "direction") ?? "right").ToLowerInvariant();
            var arrowDir = dir switch
            {
                "down" => GuiTextureFactory.ArrowDir.Down,
                "left" => GuiTextureFactory.ArrowDir.Left,
                "up" => GuiTextureFactory.ArrowDir.Up,
                _ => GuiTextureFactory.ArrowDir.Right
            };

            var style = GetEffectiveStyle(element);
            var go = new GameObject("ArrowButton", typeof(RectTransform));
            var img = go.AddComponent<Image>();

            int size = Mathf.Max(StyleInt(style, "size", 22), 8);
            int radius = Mathf.Max(StyleInt(style, "radius", 4), 0);
            var arrowColor = StyleColorOr(style, "color", new Color(0xF8 / 255f, 0xF9 / 255f, 0xFA / 255f));
            var fillColor = StyleColorOr(style, "background", new Color(0x31 / 255f, 0x33 / 255f, 0x38 / 255f));
            var borderColor = StyleColorOr(style, "borderColor", new Color(0x49 / 255f, 0x4F / 255f, 0x5C / 255f));
            int borderWidth = Mathf.Max(StyleInt(style, "borderWidth", 1), 0);

            var le = go.AddComponent<LayoutElement>();
            le.preferredWidth = size;
            le.preferredHeight = size;
            le.minWidth = size;
            le.minHeight = size;

            var btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(Capture(() => HandleElementEvents(element)));

            // Prefer the host's composed arrow texture (rounded background + border + the
            // stroked DrawArrow glyph from IridiumLayout). The built-in fallback is a flat
            // filled triangle, which is what looked wrong next to the IMGUI UI.
            if (GuiTextureFactory.TryGetExternalArrowButton(
                    size, arrowDir, fillColor, borderColor, borderWidth, radius, arrowColor,
                    out var composed))
            {
                img.sprite = ToSprite(composed, 0, $"IrisArrowButton_{arrowDir}_{size}");
                img.type = Image.Type.Simple;
                img.color = Color.white;
                img.preserveAspect = false;
                img.raycastTarget = true;
                img.useGUILayout = false;
            }
            else
            {
                ApplyBackgroundStyle(img, style, true);
                var arrowGo = new GameObject("Arrow", typeof(RectTransform));
                var arrowRect = arrowGo.GetComponent<RectTransform>();
                arrowRect.anchorMin = Vector2.zero;
                arrowRect.anchorMax = Vector2.one;
                arrowRect.offsetMin = Vector2.zero;
                arrowRect.offsetMax = Vector2.zero;
                var arrowImg = arrowGo.AddComponent<Image>();
                arrowImg.sprite = ToSprite(GuiTextureFactory.GetArrow(size, arrowDir, arrowColor), 0, $"IrisArrow_{arrowDir}_{arrowColor.ToHex()}");
                arrowImg.raycastTarget = false;
                arrowImg.useGUILayout = false;
                arrowImg.color = Color.white;
                arrowGo.transform.SetParent(go.transform, false);
            }

            go.transform.SetParent(parent, false);
        }

        private void BuildSelector(ImlElement element, Transform parent)
        {
            var valueBinding = element.GetExpression("value");
            var itemsStr = element.GetExpression("items");
            var onChanged = element.GetString("on-changed");
            var style = GetEffectiveStyle(element);

            if (string.IsNullOrEmpty(itemsStr)) return;
            var itemsObj = _evaluator.Evaluate(itemsStr);
            if (itemsObj is not IList items) return;

            string currentStr = "";
            if (!string.IsNullOrEmpty(valueBinding))
            {
                var val = _evaluator.Evaluate(valueBinding);
                currentStr = val?.ToString() ?? "";
            }

            var container = new GameObject("Selector", typeof(RectTransform));
            var hlg = container.AddComponent<HorizontalLayoutGroup>();
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = true;
            hlg.spacing = 4;

            var selectedBg = StyleColorOr(style, "selectedBg", new Color(0xD9 / 255f, 0x73 / 255f, 0xA5 / 255f));
            var selectedColor = StyleColorOr(style, "selectedColor", Color.white);
            var unselectedBg = StyleColorOr(style, "background", new Color(0x31 / 255f, 0x33 / 255f, 0x38 / 255f));
            var unselectedColor = StyleColorOr(style, "color", new Color(0xE9 / 255f, 0xEC / 255f, 0xEF / 255f));
            var radius = StyleInt(style, "radius", 8);
            var fontSize = Mathf.Max(StyleInt(style, "fontSize", 12), 8);

            if (StyleFloat(style, "width", -1f) <= 0)
            {
                var csf = container.AddComponent<ContentSizeFitter>();
                csf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
                csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            }
            else
            {
                var cle = container.AddComponent<LayoutElement>();
                cle.preferredWidth = StyleFloat(style, "width");
                cle.minWidth = cle.preferredWidth;
                cle.preferredHeight = Mathf.Max(StyleInt(style, "height", 28), 8);
                cle.minHeight = cle.preferredHeight;
            }

            container.transform.SetParent(parent, false);

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                string key, display;

                if (item is string s)
                {
                    key = s;
                    display = s;
                }
                else if (item != null)
                {
                    var t = item.GetType();
                    var keyProp = t.GetProperty("key");
                    var displayProp = t.GetProperty("displayName");
                    key = keyProp?.GetValue(item)?.ToString() ?? item.ToString();
                    display = displayProp?.GetValue(item)?.ToString() ?? item.ToString();
                }
                else continue;

                bool isSelected = key == currentStr;
                var btnGo = new GameObject("Btn_" + key, typeof(RectTransform));
                var img = btnGo.AddComponent<Image>();
                ApplyBackgroundStyle(img, style, true);
                img.color = isSelected ? selectedBg : unselectedBg;
                if (radius > 0) img.type = Image.Type.Sliced;

                var le = btnGo.AddComponent<LayoutElement>();
                le.minHeight = 24;

                var btn = btnGo.AddComponent<Button>();
                btn.targetGraphic = img;
                string capturedKey = key;
                btn.onClick.AddListener(Capture(() =>
                {
                    if (capturedKey == currentStr) return;
                    if (!string.IsNullOrEmpty(valueBinding)) SetContextValue(valueBinding, capturedKey);
                    if (!string.IsNullOrEmpty(onChanged)) ScheduleEffect(() => InvokeHandler(onChanged, capturedKey));
                    HandleElementEvents(element);
                }));

                var txtGo = new GameObject("Text", typeof(RectTransform));
                var txtRect = txtGo.GetComponent<RectTransform>();
                txtRect.anchorMin = Vector2.zero;
                txtRect.anchorMax = Vector2.one;
                txtRect.offsetMin = new Vector2(6, 2);
                txtRect.offsetMax = new Vector2(-6, -2);
                var txt = txtGo.AddComponent<Text>();
                txt.text = display;
                txt.alignment = TextAnchor.MiddleCenter;
                txt.font = ImlFonts.For(txt.text);
                txt.fontSize = fontSize;
                txt.color = isSelected ? selectedColor : unselectedColor;
                txt.horizontalOverflow = HorizontalWrapMode.Overflow;
                txtGo.transform.SetParent(btnGo.transform, false);

                btnGo.transform.SetParent(container.transform, false);
            }
        }

        private void BuildImage(ImlElement element, Transform parent)
        {
            var source = element.GetString("source");
            var go = new GameObject("Image", typeof(RectTransform));

            var le = go.AddComponent<LayoutElement>();
            if (int.TryParse(element.GetString("width"), out var w) && w > 0)
            {
                le.preferredWidth = w;
                le.minWidth = w;
            }
            if (int.TryParse(element.GetString("height"), out var h) && h > 0)
            {
                le.preferredHeight = h;
                le.minHeight = h;
            }

            if (!string.IsNullOrEmpty(source))
            {
                var tex = LoadTexture(source);
                if (tex != null)
                {
                    var raw = go.AddComponent<RawImage>();
                    raw.texture = tex;
                }
                else
                {
                    var placeholder = go.AddComponent<Image>();
                    placeholder.sprite = FlatSprite;
                    placeholder.color = new Color(1f, 1f, 1f, 0.08f);
                }
            }
            else
            {
                var placeholder = go.AddComponent<Image>();
                placeholder.sprite = FlatSprite;
                placeholder.color = new Color(1f, 1f, 1f, 0.08f);
            }

            go.transform.SetParent(parent, false);
        }

        // ---- ForEach ----

        private void BuildForEach(ImlElement element, Transform parent)
        {
            var itemsBinding = element.GetExpression("items");
            var template = element.GetString("template");

            if (string.IsNullOrEmpty(itemsBinding) || string.IsNullOrEmpty(template)) return;

            object itemsObj;
            try { itemsObj = _evaluator.Evaluate(itemsBinding); }
            catch { return; }
            if (itemsObj is not IEnumerable items) return;

            var templateElement = FindTemplate(template);
            if (templateElement == null)
            {
                Debug.LogWarning($"[Iris.Iml] ForEach template not found: {template}");
                return;
            }

            foreach (var item in items)
            {
                _evaluator.SetVariable("item", item);
                // Also keep the value for handlers that fire after this pass ends.
                _loopScopes.Add(new Dictionary<string, object> { ["item"] = item });
                try
                {
                    foreach (var child in templateElement.Children)
                        if (child is ImlElement childElement)
                            BuildElement(childElement, parent);
                }
                finally
                {
                    _loopScopes.RemoveAt(_loopScopes.Count - 1);
                }
            }
            _evaluator.SetVariable("item", null);
        }

        /// <summary>Snapshot of every loop variable currently in scope.</summary>
        private Dictionary<string, object> SnapshotScope()
        {
            var snapshot = new Dictionary<string, object>();
            foreach (var scope in _loopScopes)
                foreach (var kv in scope)
                    snapshot[kv.Key] = kv.Value;
            return snapshot;
        }

        /// <summary>Run <paramref name="action"/> with a captured ForEach scope bound.</summary>
        private void WithScope(Dictionary<string, object> scope, Action action)
        {
            if (scope == null || scope.Count == 0)
            {
                action();
                return;
            }

            try
            {
                foreach (var kv in scope) _evaluator.SetVariable(kv.Key, kv.Value);
                action();
            }
            finally
            {
                foreach (var key in scope.Keys) _evaluator.SetVariable(key, null);
            }
        }

        /// <summary>
        /// Bind the current ForEach scope into a listener. Every event callback that may
        /// evaluate an expression (on-click, on-changed, command, �? must go through this.
        /// </summary>
        private UnityAction Capture(Action action)
        {
            var scope = SnapshotScope();
            return () => WithScope(scope, action);
        }

        private UnityAction<T> Capture<T>(Action<T> action)
        {
            var scope = SnapshotScope();
            return value => WithScope(scope, () => action(value));
        }

        // ---- CustomCanvas ----

        private void BuildCustomCanvas(ImlElement element, Transform parent)
        {
            var onDraw = element.GetString("on-draw");
            var widthStr = element.GetString("width");
            var heightStr = element.GetString("height");

            int width = int.TryParse(widthStr, out var w) && w > 0 ? w : 100;
            int height = int.TryParse(heightStr, out var h) && h > 0 ? h : 100;

            var go = new GameObject("CustomCanvas", typeof(RectTransform));
            var le = go.AddComponent<LayoutElement>();
            le.preferredWidth = width;
            le.minWidth = width;
            le.preferredHeight = height;
            le.minHeight = height;

            if (_drawHandlers.TryGetValue(onDraw, out var handler))
            {
                var relay = go.AddComponent<DrawRelayGraphic>();
                relay.raycastTarget = false;
                relay.Init(handler, _dataContext);
            }

            go.transform.SetParent(parent, false);
        }

        // ---- Attribute / style resolution ----

        private string ResolveAttributeValue(ImlElement element, string attrName)
        {
            if (!element.Attributes.TryGetValue(attrName, out var attr)) return "";
            switch (attr.Type)
            {
                case AttributeType.String: return attr.StringValue ?? "";
                case AttributeType.Expression:
                    try { return _evaluator.Evaluate(attr.Expression)?.ToString() ?? ""; }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[Iris.Iml] Failed to evaluate expression '{attr.Expression}': {ex.Message}");
                        return "";
                    }
                case AttributeType.Template:
                    if (attr.Parts == null) return "";
                    var sb = new System.Text.StringBuilder();
                    foreach (var part in attr.Parts)
                    {
                        if (part.IsExpression)
                        {
                            try { sb.Append(_evaluator.Evaluate(part.Value)?.ToString() ?? ""); }
                            catch { }
                        }
                        else sb.Append(part.Value);
                    }
                    return sb.ToString();
                case AttributeType.Boolean: return attr.BoolValue ? "true" : "false";
                case AttributeType.StyleObject: return "";
                default: return attr.StringValue ?? "";
            }
        }

        private bool ReadBool(string expression)
        {
            if (string.IsNullOrEmpty(expression)) return false;
            try { return _evaluator.Evaluate(expression) is bool b && b; }
            catch { return false; }
        }

        private ImlStyle GetEffectiveStyle(ImlElement element)
        {
            var merged = new ImlStyle();
            if (element == null) return merged;
            var tag = element.TagName?.ToLowerInvariant();
            // class/id may be expressions (class={cond ? 'primary' : 'element'}), so resolve
            // them instead of reading the raw string value.
            var cls = ResolveAttributeValue(element, "class").ToLowerInvariant();
            var id = ResolveAttributeValue(element, "id").ToLowerInvariant();

            // 1. Selector-based styles (sorted by specificity ascending)
            foreach (var ss in _selectorStyles)
            {
                if (ss.Selector != null && ss.Selector.Matches(tag, cls, id))
                    foreach (var kv in ss.Setters)
                        merged.Setters[kv.Key] = kv.Value;
            }

            // 2. Named style from cache (via style="name")
            if (element.Attributes.TryGetValue("style", out var styleAttr))
            {
                if (styleAttr.Type == AttributeType.String || styleAttr.Type == AttributeType.Expression)
                {
                    var styleName = ResolveAttributeValue(element, "style");
                    if (!string.IsNullOrEmpty(styleName) && _styleCache.TryGetValue(styleName.ToLowerInvariant(), out var namedStyle))
                        foreach (var kv in namedStyle.Setters)
                            merged.Setters[kv.Key] = kv.Value;
                }
                // 3. Inline StyleObject: style={{ key: value, ... }}
                else if (styleAttr.Type == AttributeType.StyleObject && styleAttr.StyleEntries != null)
                {
                    foreach (var entry in styleAttr.StyleEntries)
                        if (!string.IsNullOrEmpty(entry.Property))
                            merged.Setters[entry.Property] = entry.Value;
                }
            }

            // 4. Built-in theme values for semantic names (title/subtitle/padding/�?.
            //    The IMGUI engine mapped these to IridiumLayout's theme; the IML files rely
            //    on them instead of declaring <Style> entries. Explicit styles win.
            ApplySemanticTheme(element, merged);

            return merged;
        }

        /// <summary>Alternating background counter, reset per rebuild so colors stay stable.</summary>
        /// <summary>
        /// Background shade comes from the element's source line instead of a running
        /// counter: the counter depended on traversal order, so switching tabs could flip
        /// the shade of containers that did not change (visible as a flash).
        /// </summary>
        private static bool AlternateBackground(ImlElement element) => (element.SourceLine & 1) == 0;

        /// <summary>
        /// Maps the semantic names used by the IML files to the same theme values the IMGUI
        /// engine used (see IridiumLayout.ResolutionResources):
        ///   text: title 24/#F8F9FA, subtitle 18/#F1F3F5, secondary|hint 12/#7D7E7F, label 12/#E9ECEF
        ///   buttons: primary #D973A5/#FFFFFF r8, element #313338/#E9ECEF r8
        ///   containers: class "padding" �?8px padding, class "background" �?alternating
        ///               #151617 / #0D0E0F with radius 16
        /// </summary>
        private void ApplySemanticTheme(ImlElement element, ImlStyle style)
        {
            if (style?.Setters == null) return;

            var tag = element.TagName?.ToLowerInvariant() ?? "";
            var cls = ResolveAttributeValue(element, "class").Trim().ToLowerInvariant();
            var styleName = ResolveAttributeValue(element, "style").Trim().ToLowerInvariant();
            var key = string.IsNullOrEmpty(styleName) ? cls : styleName;

            void SetIfMissing(string property, string value)
            {
                if (!style.Setters.ContainsKey(property)) style.Setters[property] = value;
            }

            bool isText = tag == "text" || tag == "link";
            if (isText)
            {
                switch (key)
                {
                    case "title":
                        SetIfMissing("fontSize", ImlTheme.TitleSize.ToString());
                        SetIfMissing("color", ImlTheme.Html(ImlTheme.TextTitle));
                        SetIfMissing("textMargin", "8");
                        break;
                    case "subtitle":
                        SetIfMissing("fontSize", ImlTheme.SubtitleSize.ToString());
                        SetIfMissing("color", ImlTheme.Html(ImlTheme.TextSubtitle));
                        SetIfMissing("textMargin", "4");
                        break;
                    case "secondary":
                    case "hint":
                    case "text-secondary":
                        SetIfMissing("fontSize", ImlTheme.TextSize.ToString());
                        SetIfMissing("color", ImlTheme.Html(ImlTheme.TextMuted));
                        break;
                    case "text-title":
                        SetIfMissing("color", ImlTheme.Html(ImlTheme.TextTitle));
                        break;
                    case "text-subtitle":
                        SetIfMissing("color", ImlTheme.Html(ImlTheme.TextSubtitle));
                        break;
                    case "text-normal":
                    case "label":
                        SetIfMissing("fontSize", ImlTheme.TextSize.ToString());
                        SetIfMissing("color", ImlTheme.Html(ImlTheme.TextNormal));
                        break;
                    case "":
                        if (tag == "link") SetIfMissing("color", ImlTheme.Html(ImlTheme.Accent));
                        else SetIfMissing("fontSize", ImlTheme.TextSize.ToString());
                        break;
                    default:
                        SetIfMissing("fontSize", ImlTheme.TextSize.ToString());
                        break;
                }
                return;
            }

            if (tag == "button" || tag == "arrowbutton" || tag == "checkbox" || tag == "switch")
            {
                // class/style may both carry the semantic name (a tab is
                // class="primary" style="tab"), so match on either.
                bool isPrimary = key.Contains("primary");
                bool isElement = key.Contains("element");

                if (isPrimary)
                {
                    SetIfMissing("background", ImlTheme.Html(ImlTheme.Accent));
                    SetIfMissing("color", ImlTheme.Html(ImlTheme.AccentText));
                    SetIfMissing("radius", ImlTheme.ControlRadius.ToString());
                }
                else if (isElement)
                {
                    SetIfMissing("background", ImlTheme.Html(ImlTheme.Control));
                    SetIfMissing("color", ImlTheme.Html(ImlTheme.TextNormal));
                    SetIfMissing("radius", ImlTheme.ControlRadius.ToString());
                }
                else if (tag == "button" || tag == "arrowbutton")
                {
                    // IMGUI's GetButtonStyle fell back to the Element style for every
                    // button that was not explicitly "primary"; without this a button
                    // with no class renders as a plain white rectangle.
                    SetIfMissing("background", ImlTheme.Html(ImlTheme.Control));
                    SetIfMissing("color", ImlTheme.Html(ImlTheme.TextNormal));
                    SetIfMissing("radius", ImlTheme.ControlRadius.ToString());
                }
                return;
            }

            if (tag == "vbox" || tag == "hbox" || tag == "view" || tag == "iris" || tag == "if" || tag == "")
            {
                if (cls.Contains("padding")) SetIfMissing("padding", ImlTheme.ContainerPadding.ToString());
                if (cls.Contains("background"))
                {
                    bool alternate = AlternateBackground(element);
                    SetIfMissing("background", alternate ? ImlTheme.Html(ImlTheme.WindowAlt) : ImlTheme.Html(ImlTheme.Window));
                    SetIfMissing("radius", ImlTheme.ContainerRadius.ToString());
                }
            }
        }

        // ---- Events ----

        private bool HasEventHandlers(ImlElement element)
        {
            foreach (var kv in element.Attributes)
                if (kv.Key.StartsWith("on-") && !kv.Key.StartsWith("data-on-"))
                    return true;
            return false;
        }

        private void HandleElementEvents(ImlElement element)
        {
            foreach (var kv in element.Attributes)
            {
                if (kv.Key.StartsWith("on-") && !kv.Key.StartsWith("data-on-"))
                {
                    var spec = ResolveAttributeValue(element, kv.Key);
                    if (!string.IsNullOrEmpty(spec)) InvokeHandlerString(spec);
                }
            }
        }

        private void InvokeHandlerString(string spec)
        {
            string name = spec;
            string arg = null;
            var pi = spec.IndexOf('(');
            if (pi > 0 && spec.EndsWith(")"))
            {
                name = spec.Substring(0, pi).Trim();
                var a = spec.Substring(pi + 1, spec.Length - pi - 2).Trim();
                if ((a.StartsWith("'") && a.EndsWith("'")) || (a.StartsWith("\"") && a.EndsWith("\"")))
                    arg = a.Substring(1, a.Length - 2);
                else if (!string.IsNullOrEmpty(a))
                {
                    var ev = _evaluator.Evaluate(a);
                    arg = ev?.ToString();
                }
            }
            if (arg != null) InvokeHandler(name, arg);
            else InvokeHandler(name, null);
        }

        private void InvokeCommand(string commandPath)
        {
            if (string.IsNullOrEmpty(commandPath)) return;
            try
            {
                var command = _evaluator.Evaluate(commandPath);
                if (command is System.Windows.Input.ICommand cmd && cmd.CanExecute(null))
                    cmd.Execute(null);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Iris.Iml] Command '{commandPath}' failed: {ex.Message}");
            }
        }

        private void InvokeHandler(string name, object param)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (_handlers.TryGetValue(name, out var h)) h();
            else if (_genericHandlers.TryGetValue(name, out var gh)) gh(param);
            MarkHandlerInvoked();
            OnHandlerInvoked?.Invoke();
        }

        /// <summary>
        /// UGUI callbacks fire from input handling; handlers are allowed to mutate the
        /// hierarchy, so run them immediately (the IMGUI backend deferred to the end of
        /// the pass) but guard against handler exceptions.
        /// </summary>
        private void ScheduleEffect(Action effect)
        {
            if (effect == null) return;
            try { effect(); }
            catch (Exception ex) { Debug.LogError($"[Iris.Iml] Effect error: {ex.Message}"); }
        }

        private void OnDataContextPropertyChanged(string path, object oldVal, object newVal) => _dirty = true;

        // ---- Shared style application ----

        private void ApplyCommonStyle(GameObject go, ImlElement element) => ApplyCommonStyle(go, element, null);

        private void ApplyCommonStyle(GameObject go, ImlElement element, ImlStyle cachedStyle)
        {
            var style = cachedStyle ?? GetEffectiveStyle(element);
            if (style?.Setters == null) return;

            if (style.Setters.TryGetValue("display", out var disp) && disp == "none")
            {
                go.SetActive(false);
                return;
            }

            var le = GetOrAddLayoutElement(go);

            if (TryStyleFloat(style, "width", out var w) && w > 0) le.preferredWidth = w;
            if (TryStyleFloat(style, "height", out var h) && h > 0) le.preferredHeight = h;
            if (TryStyleFloat(style, "minWidth", out var minW) && minW > 0) le.minWidth = minW;
            if (TryStyleFloat(style, "minHeight", out var minH) && minH > 0) le.minHeight = minH;

            if (TryStyleFloat(style, "flexGrow", out var grow) && grow > 0)
            {
                var pLg = go.transform.parent?.GetComponent<HorizontalOrVerticalLayoutGroup>();
                if (pLg is HorizontalLayoutGroup) le.flexibleWidth = grow;
                else if (pLg is VerticalLayoutGroup) le.flexibleHeight = grow;
                else { le.flexibleWidth = grow; le.flexibleHeight = grow; }
            }

            if (TryStyleFloat(style, "opacity", out var alpha) && alpha < 1f)
                (go.GetComponent<CanvasGroup>() ?? go.AddComponent<CanvasGroup>()).alpha = alpha;

            if (style.Setters.TryGetValue("textAlign", out var ta))
            {
                var txt = go.GetComponentInChildren<Text>();
                if (txt != null)
                    txt.alignment = ta switch
                    {
                        "left" => TextAnchor.MiddleLeft, "center" => TextAnchor.MiddleCenter,
                        "right" => TextAnchor.MiddleRight, _ => txt.alignment
                    };
            }

            if (style.Setters.TryGetValue("whiteSpace", out var ws) && ws == "nowrap")
            {
                var txt = go.GetComponentInChildren<Text>();
                if (txt != null) txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            }

            if (style.Setters.TryGetValue("overflow", out var ov) && ov == "hidden")
            {
                if (go.GetComponent<Mask>() == null)
                {
                    var maskImg = go.GetComponent<Image>() ?? go.AddComponent<Image>();
                    maskImg.sprite = FlatSprite;
                    maskImg.color = Color.white;
                    maskImg.raycastTarget = false;
                    go.AddComponent<Mask>().showMaskGraphic = false;
                }
            }

            var rect = go.GetComponent<RectTransform>();
            if (rect == null) return;

            if (style.Setters.TryGetValue("position", out var pos) && pos == "absolute")
            {
                le.ignoreLayout = true;
                float? t = null, r = null, b = null, l = null;
                if (TryStyleFloat(style, "top", out var tv)) t = tv;
                if (TryStyleFloat(style, "right", out var rv)) r = rv;
                if (TryStyleFloat(style, "bottom", out var bv)) b = bv;
                if (TryStyleFloat(style, "left", out var lv)) l = lv;
                float lo = l ?? 0, ro = r ?? 0, to = t ?? 0, bo = b ?? 0;
                rect.anchorMin = new Vector2(l.HasValue ? 0 : r.HasValue ? 1 : rect.anchorMin.x, b.HasValue ? 0 : t.HasValue ? 1 : rect.anchorMin.y);
                rect.anchorMax = new Vector2(r.HasValue ? 1 : l.HasValue ? 0 : rect.anchorMax.x, t.HasValue ? 1 : b.HasValue ? 0 : rect.anchorMax.y);
                rect.offsetMin = new Vector2(lo, bo); rect.offsetMax = new Vector2(-ro, -to);
                return;
            }

            if (style.Setters.TryGetValue("anchor", out var anchor))
            {
                le.ignoreLayout = true;
                switch (anchor.ToLowerInvariant())
                {
                    case "topleft":      SetAnchor(rect, 0, 1, 0, 1, 0, 1); break;
                    case "topcenter":    SetAnchor(rect, 0.5f, 1, 0.5f, 1, 0.5f, 1); break;
                    case "topright":     SetAnchor(rect, 1, 1, 1, 1, 1, 1); break;
                    case "centerleft":   SetAnchor(rect, 0, 0.5f, 0, 0.5f, 0, 0.5f); break;
                    case "center":       SetAnchor(rect, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f); break;
                    case "centerright":  SetAnchor(rect, 1, 0.5f, 1, 0.5f, 1, 0.5f); break;
                    case "bottomleft":   SetAnchor(rect, 0, 0, 0, 0, 0, 0); break;
                    case "bottomcenter": SetAnchor(rect, 0.5f, 0, 0.5f, 0, 0.5f, 0); break;
                    case "bottomright":  SetAnchor(rect, 1, 0, 1, 0, 1, 0); break;
                    case "stretch":      SetAnchor(rect, 0, 0, 1, 1, 0.5f, 0.5f); break;
                }
                if (TryStyleFloat(style, "x", out var px)) rect.anchoredPosition = new Vector2(px, rect.anchoredPosition.y);
                if (TryStyleFloat(style, "y", out var py)) rect.anchoredPosition = new Vector2(rect.anchoredPosition.x, py);
            }
        }

        private static void SetAnchor(RectTransform rt, float minX, float minY, float maxX, float maxY, float pivotX, float pivotY)
        {
            rt.anchorMin = new Vector2(minX, minY);
            rt.anchorMax = new Vector2(maxX, maxY);
            rt.pivot = new Vector2(pivotX, pivotY);
            rt.anchoredPosition = Vector2.zero;
            rt.sizeDelta = Vector2.zero;
        }

        private void BuildSlotImage(ImlElement element, Transform container)
        {
            var go = new GameObject("SlotImage", typeof(RectTransform));
            var img = go.AddComponent<Image>();
            img.raycastTarget = false;
            var rect = go.GetComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.sizeDelta = Vector2.zero;
            rect.anchoredPosition = Vector2.zero;
            go.AddComponent<LayoutElement>().ignoreLayout = true;
            var slotStyle = GetEffectiveStyle(element);
            if (TryParseColor(slotStyle, out var c)) img.color = c;
            var source = element.GetString("source");
            if (!string.IsNullOrEmpty(source))
            {
                var tex = LoadTexture(source);
                if (tex != null)
                {
                    var raw = go.AddComponent<RawImage>();
                    raw.texture = tex;
                    raw.color = img.color;
                    UnityEngine.Object.Destroy(img);
                }
            }
            if (TryStyleFloat(slotStyle, "opacity", out var opacity))
                (go.GetComponent<CanvasGroup>() ?? go.AddComponent<CanvasGroup>()).alpha = opacity;
            ApplyCommonStyle(go, element, slotStyle);
            go.transform.SetParent(container, false);
            go.transform.SetAsFirstSibling();
        }

        /// <summary>
        /// <c>align="center"</c> on a container means "center the children on the cross
        /// axis" (IMGUI did this via GUILayout alignment). UGUI expresses it through
        /// childAlignment, which only takes effect for the axis the group does not control.
        /// </summary>
        private void ApplyAlignAttribute(ImlElement element, HorizontalOrVerticalLayoutGroup lg, bool isHorizontal)
        {
            var align = ResolveAttributeValue(element, "align").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(align)) return;

            if (isHorizontal)
            {
                // Only the VERTICAL axis is "align" for a row. Using MiddleCenter here also
                // centered the children horizontally along the main axis whenever they did
                // not fill the row (rows without a <Fill>), which shifted every label.
                lg.childAlignment = align switch
                {
                    "center" => TextAnchor.MiddleLeft,
                    "right" or "end" => TextAnchor.MiddleRight,
                    "top" => TextAnchor.UpperLeft,
                    "bottom" => TextAnchor.LowerLeft,
                    _ => TextAnchor.MiddleLeft,
                };
            }
            else
            {
                lg.childAlignment = align switch
                {
                    "center" => TextAnchor.UpperCenter,
                    "right" or "end" => TextAnchor.UpperRight,
                    _ => TextAnchor.UpperLeft,
                };
            }
        }

        private void ApplyContainerPadding(ImlStyle style, HorizontalOrVerticalLayoutGroup lg, string key)
        {
            var value = StyleString(style, key);
            if (string.IsNullOrEmpty(value)) return;
            var offset = ParseOffsets(value);
            lg.padding = new RectOffset(
                S(offset.left), S(offset.right), S(offset.top), S(offset.bottom));
        }

        private void ApplyFlexAlignment(ImlStyle style, HorizontalOrVerticalLayoutGroup lg, bool isHorizontal)
        {
            string justify = null, align = null;
            if (style?.Setters != null)
            {
                style.Setters.TryGetValue("justifyContent", out justify);
                style.Setters.TryGetValue("alignItems", out align);
            }
            if (string.IsNullOrEmpty(justify) && string.IsNullOrEmpty(align)) return;

            var (vAlign, hAlign) = isHorizontal
                ? (align ?? "stretch", justify ?? "start")
                : (justify ?? "start", align ?? "stretch");

            TextAnchor anchor;
            switch (vAlign)
            {
                case "end":
                    anchor = hAlign == "end" ? TextAnchor.LowerRight : hAlign == "center" ? TextAnchor.LowerCenter : TextAnchor.LowerLeft;
                    break;
                case "center":
                    anchor = hAlign == "end" ? TextAnchor.MiddleRight : hAlign == "center" ? TextAnchor.MiddleCenter : TextAnchor.MiddleLeft;
                    break;
                default:
                    anchor = hAlign == "end" ? TextAnchor.UpperRight : hAlign == "center" ? TextAnchor.UpperCenter : TextAnchor.UpperLeft;
                    break;
            }
            lg.childAlignment = anchor;
            if (vAlign == "stretch" || string.IsNullOrEmpty(vAlign))
            {
                if (isHorizontal) lg.childForceExpandHeight = true;
                else lg.childForceExpandWidth = true;
            }
        }

        private static LayoutElement GetOrAddLayoutElement(GameObject go)
            => go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();

        private bool TryStyleFloat(ImlStyle style, string key, out float value)
        {
            value = 0;
            if (style?.Setters == null || !style.Setters.TryGetValue(key, out var s) || !float.TryParse(s, out var raw))
                return false;
            value = IsUnscaledProperty(key) ? raw : S(raw);
            return true;
        }

        private Texture2D LoadTexture(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (_textureCache.TryGetValue(path, out var cached)) return cached;
            try
            {
                var fullPath = _parser.ResolvePath(path);
                if (File.Exists(fullPath))
                {
                    var tex = new Texture2D(1, 1);
                    tex.LoadImage(File.ReadAllBytes(fullPath));
                    _textureCache[path] = tex;
                    return tex;
                }
            }
            catch { }
            return null;
        }

        // ========== Helper behaviours ==========

        /// <summary>Swaps an Image's sprite while it holds the EventSystem selection.</summary>
        private class FocusTintRelay : MonoBehaviour
        {
            private Image _target;
            private Sprite _focused;
            private Sprite _normal;

            public void Init(Image target, Sprite focused, Sprite normal)
            {
                _target = target;
                _focused = focused;
                _normal = normal;
            }

            private void Update()
            {
                if (_target == null) return;
                bool focused = EventSystem.current != null && EventSystem.current.currentSelectedGameObject == gameObject;
                var wanted = focused ? _focused : _normal;
                if (wanted != null && _target.sprite != wanted) _target.sprite = wanted;
            }
        }

        /// <summary>Persists a ScrollRect's offset across rebuilds, keyed by scrollPosition="�?.</summary>
        private class ScrollPositionRelay : MonoBehaviour
        {
            private static readonly Dictionary<string, Vector2> Positions = new();

            private ScrollRect _scroll;
            private string _key;
            private bool _restored;

            public void Init(string key, ScrollRect scroll)
            {
                _key = key;
                _scroll = scroll;
            }

            /// <summary>
            /// Restores the remembered offset right away instead of on the next Start().
            /// Waiting a frame showed the rebuilt list scrolled to the top first, which read
            /// as the whole page "twitching" when switching tabs.
            /// </summary>
            public void ApplyStored()
            {
                if (_restored || _scroll == null) return;
                _restored = true;
                if (!Positions.TryGetValue(_key, out var pos)) return;

                if (_scroll.content != null)
                    LayoutRebuilder.ForceRebuildLayoutImmediate(_scroll.content);
                _scroll.verticalNormalizedPosition = pos.y;
            }

            private void Start() => ApplyStored();

            private void OnDisable()
            {
                if (_scroll != null) Positions[_key] = _scroll.normalizedPosition;
            }
        }

        /// <summary>Bridges a <c>&lt;CustomCanvas on-draw="�?/&gt;</c> to an IMGUI draw handler.</summary>
        private class DrawRelayGraphic : MaskableGraphic
        {
            private Action<Rect, RendererInternal.DrawArgs> _handler;
            private object _context;

            public void Init(Action<Rect, RendererInternal.DrawArgs> handler, object context)
            {
                _handler = handler;
                _context = context;
            }

            protected override void OnPopulateMesh(VertexHelper vh)
            {
                // Layout is irrelevant here: the handler paints with IMGUI into this rect.
                vh.Clear();
            }

            private void LateUpdate()
            {
                if (_handler == null) return;
                try
                {
                    _handler(GetPixelAdjustedRect(), new RendererInternal.DrawArgs { Context = _context });
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[Iris.Iml] CustomCanvas draw error: {ex.Message}");
                    _handler = null;
                }
            }
        }
    }
}
