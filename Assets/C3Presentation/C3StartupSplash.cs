// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The original's splash with our overlay over it, centred in the
    // player's window from its first frame until the main menu stands. Like the startup error dialog it uses only Unity's
    // stock UI: the original's fonts and UI art are not loaded yet.
    public sealed class C3StartupSplash : MonoBehaviour
    {
        private const string Name = "C3 Startup Splash";
        // Above the menus, which stand under it before it closes.
        private const int SortingOrder = 1000;
        // The build's branding set, a folder under Branding.
        public static string BrandingSet => "Open";
        public static string OverlayResource => $"C3SplashOverlay.{BrandingSet}.2x";
        public static string MarkResource => $"C3RemakeMark.{BrandingSet}.2x";

        private PanelSettings? panelSettings;
        private Texture2D? splash;
        private C3Settings? settings;

        // Nothing in the editor, where Play opens straight to work, and
        // nothing for a game root that does not resolve: startup reports it.
        // A window sized for a splash that does not show takes its own size
        // back at once.
        internal static void Show(C3Process process)
        {
            if (!Shown(process)) process.Settings.EndSplashWindow();
        }

        private static bool Shown(C3Process process)
        {
            if (Application.isEditor || !C3MenuData.Opens(process)) return false;
            string image;
            try
            {
                image = Path.Combine(process.Install.ResolveGameRoot(), "data", "images", "helloscreen.bmp");
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            if (!File.Exists(image)) return false;

            var root = new GameObject(Name);
            DontDestroyOnLoad(root);
            C3StartupSplash view = root.AddComponent<C3StartupSplash>();
            view.settings = process.Settings;
            try
            {
                view.Build(image, process.Display.Current);
                if (view.panelSettings != null) process.ScreenFrame?.Adopt(view.panelSettings);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                Debug.LogWarning($"C3 startup splash {image} could not be read: {exception.Message}");
                Destroy(root);
            }
            return true;
        }

        // The main menu or a startup dialog stands: the splash goes after
        // the frame that draws it.
        internal static void Close()
        {
            C3StartupSplash? view = FindAnyObjectByType<C3StartupSplash>();
            if (view != null) view.CloseAfterFrame();
        }

        private void Build(string image, float displayScale)
        {
            C3DecodedBitmap bitmap = C3BitmapReader.ReadBmp(image, C3BitmapOrigin.BottomLeft);
            var pixels = new Color32[bitmap.Pixels.Length];
            for (int index = 0; index < pixels.Length; index++)
            {
                C3Rgba32 pixel = bitmap.Pixels[index];
                pixels[index] = new Color32(pixel.R, pixel.G, pixel.B, 255);
            }
            splash = new Texture2D(bitmap.Width, bitmap.Height, TextureFormat.RGBA32, mipChain: false, linear: false)
            {
                name = Name,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            splash.SetPixels32(pixels);
            splash.Apply(updateMipmaps: false, makeNoLongerReadable: true);

            var document = gameObject.AddComponent<UIDocument>();
            panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            panelSettings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("C3RuntimeTheme");
            panelSettings.scaleMode = PanelScaleMode.ConstantPixelSize;
            panelSettings.sortingOrder = SortingOrder;
            document.panelSettings = panelSettings;

            VisualElement screen = document.rootVisualElement;
            screen.style.backgroundColor = Color.black;
            screen.style.alignItems = Align.Center;
            screen.style.justifyContent = Justify.Center;
            // The original's splash at its own size on the display's scale,
            // smaller only where the window is; the overlay is drawn for that
            // splash's frame.
            var frame = new VisualElement();
            frame.style.backgroundImage = new StyleBackground(splash);
            var overlay = new VisualElement();
            overlay.style.position = Position.Absolute;
            overlay.style.left = overlay.style.top = overlay.style.right = overlay.style.bottom = 0;
            overlay.style.backgroundImage = new StyleBackground(Resources.Load<Texture2D>(OverlayResource));
            frame.Add(overlay);
            screen.Add(frame);
            screen.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                Rect bounds = screen.contentRect;
                float scale = Mathf.Min(displayScale, bounds.width / bitmap.Width, bounds.height / bitmap.Height);
                frame.style.width = bitmap.Width * scale;
                frame.style.height = bitmap.Height * scale;
            });
        }

        private void CloseAfterFrame() =>
            C3Background.Run("splash close", () => CloseAfterFrameAsync(), destroyCancellationToken);

        private async Task CloseAfterFrameAsync()
        {
            await Awaitable.EndOfFrameAsync();
            if (this != null) Destroy(gameObject);
        }

        private void OnDestroy()
        {
            settings?.EndSplashWindow();
            if (panelSettings != null) Destroy(panelSettings);
            if (splash != null) Destroy(splash);
        }
    }
}
