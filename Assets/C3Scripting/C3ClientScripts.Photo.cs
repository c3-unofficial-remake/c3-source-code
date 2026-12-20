// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3Presentation;
using C3UI.Screens.UnitControl;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Scripting
{
    internal sealed partial class C3ClientScripts
    {
        private Texture2D? shown;
        private Image? image;

        private static float2? Middle(VisualElement root, VisualElement element)
        {
            Rect whole = root.worldBound, bound = element.worldBound;
            if (element.resolvedStyle.display == DisplayStyle.None || bound.width <= 0 || whole.width <= 0) return null;
            return new float2((bound.center.x - whole.xMin) / whole.width, (bound.center.y - whole.yMin) / whole.height);
        }

        private C3UIHost Menu => Object.FindFirstObjectByType<C3UIHost>() ?? throw new C3LuaException("This game shows no menu.");

        // Opens photo mode where the match allows it.
        [C3ScriptFunction("photo.open")]
        private void OpenPhoto()
        {
            Staged("photo.open");
            C3UIHost menu = Menu;
            if (menu.PhotoMode == null) menu.TogglePhotoMode();
            if (menu.PhotoMode == null) throw new C3LuaException("client.photo.open: this match has no photo mode.");
        }

        [C3ScriptFunction("photo.close")]
        private void ClosePhoto()
        {
            Staged("photo.close");
            C3UIHost menu = Menu;
            if (menu.PhotoMode != null) menu.TogglePhotoMode();
        }

        // Takes photo mode's shot, as its Screenshot button does; waits
        // until it is saved and answers its path.
        [C3ScriptFunction("photo.shoot")]
        private async Task<string> Shoot(CancellationToken cancellationToken)
        {
            Staged("photo.shoot");
            C3PhotoMode photo = Menu.PhotoMode ?? throw new C3LuaException("client.photo.shoot: photo mode is closed.");
            string? before = photo.LastShot;
            photo.Shoot();
            while (photo.Shooting is { IsCompleted: false }) await Awaitable.NextFrameAsync(cancellationToken);
            return photo.LastShot is { } shot && shot != before ? shot : throw new C3LuaException("client.photo.shoot: the shot was not saved.");
        }

        // Shows an image file over the whole screen, fitted to it, under
        // the fade and the caption; nil takes it away.
        [C3ScriptFunction("screen.image")]
        private void ShowImage(string? path)
        {
            Staged("screen.image");
            UnitControlView hud = Hud;
            image?.RemoveFromHierarchy();
            if (shown != null) Object.Destroy(shown);
            shown = null;
            if (path == null) return;
            if (!File.Exists(path)) throw new C3LuaException($"screen.image: no file {path}.");
            shown = new Texture2D(2, 2);
            if (!shown.LoadImage(File.ReadAllBytes(path))) throw new C3LuaException($"screen.image: {path} is no image.");
            image ??= new Image
            {
                name = "screen-image", pickingMode = PickingMode.Ignore, scaleMode = ScaleMode.ScaleToFit,
                style = { position = Position.Absolute, left = 0, top = 0, right = 0, bottom = 0, backgroundColor = Color.black }
            };
            image.image = shown;
            hud.ShowOverScreen(image);
        }
    }
}
