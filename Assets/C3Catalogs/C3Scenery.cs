// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;

namespace C3Gameplay
{
    // What the gameplay data says of scenery by its names, beyond what it
    // yields: the names a winter map leaves out, those only a desert map
    // shows, those the editor's palettes hide, a felled tree's stumps, a
    // sown field's model and looks, and the deposits mines stand on. Built
    // once from the gameplay data with the object catalog and never
    // changed; the object and construction catalogs carry it.
    public sealed class C3Scenery
    {
        private readonly string[] winterDropped;
        private readonly string[] desertOnly;
        private readonly HashSet<string> hidden;
        private readonly C3Stump[] stumps;
        private readonly string[] fieldLooks;
        private readonly string winterLook;
        private readonly string? fieldModel;
        private readonly Dictionary<string, C3DepositModel> deposits = new(StringComparer.Ordinal);
        private readonly C3DepositModel[] depositModels;

        // Scenery with no names: no deposits, stumps or sown field.
        public C3Scenery() : this(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<C3Stump>(), Array.Empty<string>(), string.Empty, null, Array.Empty<C3DepositModel>())
        {
        }

        public C3Scenery(IEnumerable<string> winterDropped, IEnumerable<string> desertOnly, IEnumerable<string> hidden,
            IEnumerable<C3Stump> stumps, IEnumerable<string> fieldLooks, string winterLook, string? fieldModel,
            IEnumerable<C3DepositModel> deposits)
        {
            this.winterDropped = new List<string>(winterDropped).ToArray();
            this.desertOnly = new List<string>(desertOnly).ToArray();
            this.hidden = new HashSet<string>(hidden, StringComparer.Ordinal);
            this.stumps = new List<C3Stump>(stumps).ToArray();
            this.fieldLooks = new List<string>(fieldLooks).ToArray();
            this.winterLook = winterLook ?? string.Empty;
            if (fieldModel != null && fieldModel.Length == 0)
                throw new ArgumentException("A mill sows a named field.", nameof(fieldModel));
            this.fieldModel = fieldModel;
            foreach (C3DepositModel model in deposits) this.deposits[model.Model] = model;
            depositModels = new List<C3DepositModel>(this.deposits.Values).ToArray();
        }

        // Whether a winter map leaves the scenery of this name out.
        public bool WinterDrops(string name) => Contains(winterDropped, name);

        // Whether only a desert map shows the scenery of this name.
        public bool DesertOnly(string name) => Contains(desertOnly, name);

        // Whether the editor's palettes leave the object of this name out.
        public bool Hidden(string name) => hidden.Contains(name);

        // A felled tree's stumps, in the order their roll takes them.
        public IReadOnlyList<C3Stump> Stumps => stumps;

        public C3Stump Stump(byte number)
        {
            foreach (C3Stump stump in stumps)
                if (stump.Number == number) return stump;
            throw new ArgumentOutOfRangeException(nameof(number), $"No stump is numbered {number}.");
        }

        // The stump a map's saved mesh names; 0 for another mesh.
        public byte StumpOfMesh(string? mesh)
        {
            if (mesh == null) return 0;
            foreach (C3Stump stump in stumps)
                if (string.Equals(stump.Mesh, mesh, StringComparison.Ordinal)) return stump.Number;
            return 0;
        }

        // A sown field's material at a growth stage (C3FieldVisualStage), its
        // winter look in winter.
        public string FieldLook(int stage, bool winter)
        {
            if (stage < 0 || stage >= fieldLooks.Length)
                throw new ArgumentOutOfRangeException(nameof(stage), $"No field look for stage {stage}.");
            string look = fieldLooks[stage];
            return winter ? look + winterLook : look;
        }

        // The scenery model a mill sows (the rules' sowing), food where it
        // stands.
        public string FieldModel => fieldModel ??
            throw new InvalidOperationException("No gameplay data has named the field a mill sows.");

        public ContentKey FieldContent => new("c3.object:env/" + FieldModel);

        // Whether the scenery of this name is the field a mill sows.
        public bool IsField(string name) => string.Equals(fieldModel, name, StringComparison.Ordinal);

        // The deposit an object model stands for, by its name; none for
        // anything else. A deposit's desert look is the same deposit.
        public C3ResourceDepositKind DepositKind(string name) =>
            deposits.TryGetValue(name, out C3DepositModel model) ? model.Kind : default;

        // The deposit an object's content key stands for, by its model.
        public bool TryDepositKind(ContentKey content, out C3ResourceDepositKind kind)
        {
            kind = default;
            const string prefix = "c3.object:";
            if (!content.Value.StartsWith(prefix, StringComparison.Ordinal)) return false;
            int separator = content.Value.LastIndexOf('/');
            if (separator < prefix.Length || separator == content.Value.Length - 1) return false;
            kind = DepositKind(content.Value[(separator + 1)..]);
            return kind != default;
        }

        // A deposit model by its name, both looks of every deposit.
        public bool TryDeposit(string name, out C3DepositModel model) => deposits.TryGetValue(name, out model);

        // Every deposit model, both looks.
        public IReadOnlyList<C3DepositModel> DepositModels => depositModels;

        private static bool Contains(string[] fragments, string name)
        {
            foreach (string fragment in fragments)
                if (name.Contains(fragment, StringComparison.Ordinal)) return true;
            return false;
        }
    }

    // A felled tree's stump: the original's number (its mesh's), the
    // scenery model drawing it, the mesh a map saves, the roll above which
    // it falls (any where null; the first taking the roll wins), and its
    // size's rescale, MinimumScale + u * ScaleSpread.
    public readonly struct C3Stump
    {
        public C3Stump(byte number, string model, string mesh, float? above, float minimumScale, float scaleSpread)
        {
            Number = number;
            Model = model;
            Mesh = mesh;
            Above = above;
            MinimumScale = minimumScale;
            ScaleSpread = scaleSpread;
        }

        public readonly byte Number;
        public readonly string Model;
        public readonly string Mesh;
        public readonly float? Above;
        public readonly float MinimumScale;
        public readonly float ScaleSpread;
    }
}
