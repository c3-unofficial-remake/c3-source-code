// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;

namespace C3World
{
    // A semantic surface and coordinates within it, independent of panel
    // scale, screen pixels and command-panel cell rearrangement.
    public abstract class C3PlayerUiHover
    {
        private C3PlayerUiHover(float2 position) => Position = position;
        public float2 Position { get; }
        public sealed class Command : C3PlayerUiHover
        {
            public Command(string commandId, float2 position) : base(position) => CommandId = commandId;
            public string CommandId { get; }
            public override string ToString() => $"{CommandId} {Position}";
        }
        public sealed class Minimap : C3PlayerUiHover
        {
            public Minimap(float2 position) : base(position) { }
            public override string ToString() => $"minimap {Position}";
        }
        // Any other HUD or dialog element, by the name of the nearest named
        // element under the pointer.
        public sealed class Element : C3PlayerUiHover
        {
            public Element(string name, float2 position) : base(position) => Name = name;
            public string Name { get; }
            public override string ToString() => $"#{Name} {Position}";
        }

        internal bool Near(C3PlayerUiHover? other) => other != null &&
            (this is Minimap && other is Minimap ||
             this is Command left && other is Command right && left.CommandId == right.CommandId ||
             this is Element element && other is Element same && element.Name == same.Name) &&
            math.distance(Position, other.Position) < 1f / 65535;
    }
}
