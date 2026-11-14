using System;
using UnityEngine;

namespace Iris.Iml
{
    /// <summary>
    /// Single source of truth for the settings UI look, shared by the UGUI layout toolkit
    /// (Iridium.UI.Layout) and this renderer. Hosts may override the values at startup; the
    /// renderer reads them when it applies the semantic theme to an element.
    /// </summary>
    public static class ImlTheme
    {
        public static Color Window = Hex(0x2B2530);
        public static Color WindowAlt = Hex(0x241F29);
        public static Color Backdrop = new Color(0f, 0f, 0f, 0.55f);
        public static Color Surface = Hex(0x1A161D);
        public static Color Control = Hex(0x453A4A);
        public static Color ControlBorder = Hex(0x574C5E);
        public static Color Accent = Hex(0xD973A5);
        public static Color AccentText = Color.white;
        public static Color TextTitle = Hex(0xFAFAFA);
        public static Color TextSubtitle = Hex(0xF1EFF3);
        public static Color TextNormal = Hex(0xEDEAF0);
        public static Color TextMuted = Hex(0xB0ADB8);
        public static Color Separator = new Color(1f, 1f, 1f, 0.05f);

        /// <summary>Card fill for <c>class="background"</c> containers (slightly above the window).</summary>
        public static Color Card = Hex(0x332C39);
        public static Color CardAlt = Hex(0x2E2734);



        public static int TextSize = 13;
        public static int SubtitleSize = 17;
        public static int TitleSize = 22;
        public static int ControlRadius = 10;
        public static int ContainerRadius = 14;
        public static int ContainerPadding = 10;
        public static int Spacing = 10;

        /// <summary>Extra breathing room above headings; this is what separates sections now
        /// that the per-row separators are gone.</summary>
        public static int TitleMargin = 16;
        public static int SubtitleMargin = 12;

        public static Color Hex(int rgb)
            => new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

        /// <summary>Hex string for the style-setter pipeline (e.g. "#D973A5").</summary>
        public static string Html(Color color)
            => "#" + ColorUtility.ToHtmlStringRGBA(color);
    }
}
