// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using C3Lua;
using C3MapGenerator;
using C3Runtime;
using C3World;

namespace C3Scripting
{
    // Map generation in the server runtime, with the
    // generators its packages' entries composed of fields, values and steps.
    internal sealed partial class C3ServerScripts
    {
        // What one layout or generate may run.
        private const double GenerationSeconds = 600;
        // What one package's entry may run.
        private const double EntrySeconds = 30;

        // A side's identity changes with its addon set or a catalog reset.
        // A caller from a retired side can finish, but cannot repopulate it.
        private sealed class SidePool
        {
            private readonly C3AddonSet addons;
            private readonly string stamp;

            public SidePool(C3AddonSet addons, string stamp)
            {
                this.addons = addons;
                this.stamp = stamp;
            }

            public bool Matches(C3AddonSet requested, string currentStamp) =>
                stamp == currentStamp && addons.Key == requested.Key && addons.HasSameServerEntries(requested);

            public C3ServerScripts? Idle { get; set; }
        }

        [C3ProcessShared("one side per game root and its current addon set, with at most one idle server runtime")]
        private static readonly Dictionary<string, SidePool> Sides = new(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        internal sealed class CatalogGeneration { }

        [C3ProcessShared("the generation of the catalog cache shared by the runtime pool")]
        private static CatalogGeneration catalogGeneration = new();

        internal static CatalogGeneration CurrentCatalogGeneration
        {
            get { lock (Sides) return catalogGeneration; }
        }

        private C3GeneratorApi? generator;
        // What the entries registered, each table with its id and the addon
        // whose entry registered it, in the order they came: fields, values
        // by field, steps and generators. Once every entry ran,
        // host/gen/compose makes the generators of them, and C# reads each
        // one's schema and its layout and generate functions by id.
        private readonly List<Registration> fields = new(), values = new(), steps = new(), registering = new();
        private string entering = string.Empty;
        private C3GeneratorDefinition[] registered = Array.Empty<C3GeneratorDefinition>();
        private readonly Dictionary<string, (int Layout, int Generate, int Resolve)> functions = new(StringComparer.Ordinal);
        private bool entered;

        // A runtime with no match yet, its addons' packages mounted by their
        // ids beside the core packages and the original's seam, and each
        // package's server entry run, the core packages' first.
        private static C3ServerScripts Make(string gameRoot, C3AddonSet addons, string package,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scripts = new C3ServerScripts { owned = true };
            var sets = new C3ScriptSets();
            scripts.sets = sets;
            try
            {
                scripts.generator = new C3GeneratorApi(addons, gameRoot);
                string assets = C3GameInstallation.Builtin;
                (string Alias, string Folder)[] mounted = C3LuaState.Packages(addons).ToArray();
                C3ScriptHost host = C3ScriptHost.Create("server", package, MemoryBytes, scripts.Seconds, binder =>
                    {
                        sets.Bind(binder);
                        scripts.Bind(binder);
                        new C3MissionScriptApi(scripts).Bind(binder);
                        foreach (C3GeneratorApi.Function function in Enum.GetValues(typeof(C3GeneratorApi.Function)))
                            binder.Function("gen." + C3GeneratorApi.Name(function), stack => scripts.generator.Call(stack, (int)function));
                        binder.Function("gen.field", stack => scripts.Add(stack, scripts.fields, "gen.field", 1, null));
                        binder.Function("gen.value", stack => scripts.Add(stack, scripts.values, "gen.value", 2, Field(stack)));
                        binder.Function("gen.step", stack => scripts.Add(stack, scripts.steps, "gen.step", 1, null));
                        binder.Function("gen.register", stack => scripts.Add(stack, scripts.registering, "gen.register", 1, null));
                        binder.Function("gen.get_field", stack => scripts.Get(stack, scripts.fields, null, 1));
                        binder.Function("gen.get_value", stack => scripts.Get(stack, scripts.values, Field(stack), 2));
                        binder.Function("gen.get_step", stack => scripts.Get(stack, scripts.steps, null, 1));
                        binder.Function("gen.get", stack => scripts.Get(stack, scripts.registering, null, 1));
                        binder.Function("gen.remove_value", scripts.RemoveValue);
                    },
                    mounted.Prepend(("original", Path.Combine(assets, "original"))).ToArray());
                scripts.host = host;
                sets.Attach(host);
                using (host.CancelWith(cancellationToken))
                {
                    foreach (C3Addon layer in addons.Layers)
                        if (layer.Manifest.Entry?.Server is { } entry)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            scripts.entering = layer.Id;
                            host.Enter($"@{layer.Id}/{Path.ChangeExtension(entry, null).Replace('\\', '/')}", EntrySeconds);
                        }
                    scripts.entered = true;
                    scripts.Compose();
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (C3LuaException exception)
            {
                scripts.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidDataException($"An addon's server entry failed: {exception.Message}", exception);
            }
            catch
            {
                scripts.Dispose();
                throw;
            }
            return scripts;
        }

        private sealed class Registration
        {
            public string Field = string.Empty;
            public string Id = string.Empty;
            public string Addon = string.Empty;
            public int Table;
        }

        // A value's field: the first argument of gen.value, gen.get_value
        // and gen.remove_value.
        private static string? Field(IntPtr stack) => C3Luau.Type(stack, 1) == C3Luau.String ? C3Luau.Text(stack, 1) : null;

        private static string? TextField(IntPtr stack, int index, string key)
        {
            C3Luau.GetField(stack, index, C3Luau.Key(key));
            string? text = C3Luau.Type(stack, -1) == C3Luau.String ? C3Luau.Text(stack, -1) : null;
            C3Luau.SetTop(stack, -2);
            return text;
        }

        // Adds the table at index under its id, which no other of its kind
        // (of its field, for a value) has; a value with "after" goes after
        // that value of its field, else last. Only while the entries run.
        private int Add(IntPtr stack, List<Registration> list, string call, int index, string? field)
        {
            if (entered) throw new C3LuaException($"{call}: only an addon's entry registers, while its runtime is made.");
            if (index == 2 && string.IsNullOrEmpty(field)) throw new C3LuaException($"{call} takes a field's id first.");
            if (C3Luau.Type(stack, index) != C3Luau.Table) throw new C3LuaException($"{call} takes a table.");
            string? id = TextField(stack, index, "id");
            if (string.IsNullOrEmpty(id)) throw new C3LuaException($"{call}: the id is empty.");
            string of = field == null ? string.Empty : $" of the field '{field}'";
            if (list.Find(each => each.Id == id && each.Field == (field ?? string.Empty)) is { } taken)
                throw new C3LuaException(
                    $"{call}: the addons '{taken.Addon}' and '{entering}' both register the id '{id}'{of}.");
            var added = new Registration { Field = field ?? string.Empty, Id = id, Addon = entering, Table = C3Luau.Reference(stack, index) };
            int at = list.Count;
            if (field != null && TextField(stack, index, "after") is { } after)
            {
                int found = list.FindIndex(each => each.Field == field && each.Id == after);
                if (found < 0) throw new C3LuaException($"{call}: the value '{id}' goes after '{after}', which '{field}' has not.");
                at = found + 1;
            }
            list.Insert(at, added);
            return 0;
        }

        // The table an entry registered under an id, for a later entry to
        // change in place; nil for none.
        private int Get(IntPtr stack, List<Registration> list, string? field, int index)
        {
            string? id = C3Luau.Type(stack, index) == C3Luau.String ? C3Luau.Text(stack, index) : null;
            Registration? found = list.Find(each => each.Id == id && each.Field == (field ?? string.Empty));
            if (found == null) C3Luau.PushNil(stack);
            else C3Luau.PushReference(stack, found.Table);
            return 1;
        }

        // gen.remove_value(field, id): takes a value out, whichever addon added it.
        private int RemoveValue(IntPtr stack)
        {
            if (entered) throw new C3LuaException("gen.remove_value: only an addon's entry changes the registries, while its runtime is made.");
            string? field = Field(stack);
            string? id = C3Luau.Type(stack, 2) == C3Luau.String ? C3Luau.Text(stack, 2) : null;
            int found = values.FindIndex(each => each.Field == field && each.Id == id);
            if (found < 0) throw new C3LuaException($"gen.remove_value: the field '{field}' has no value '{id}'.");
            values.RemoveAt(found);
            return 0;
        }

        // Composes the generators of the registrations (host/gen/compose)
        // and reads each one's schema and its layout and generate
        // functions; the table without them is the schema.
        private void Compose()
        {
            C3ScriptHost scripts = host!;
            int require = 0, compose = 0, composed = 0;
            scripts.Read(stack =>
            {
                C3Luau.GetGlobal(stack, C3Luau.Key("require"));
                require = C3Luau.Reference(stack, -1);
            });
            scripts.Call(require, state =>
            {
                C3Luau.Push(state, "@host/gen/compose");
                return 1;
            }, EntrySeconds, state => compose = C3Luau.Reference(state, -1));
            scripts.Call(compose, state =>
            {
                foreach (List<Registration> list in new[] { fields, values, steps, registering })
                {
                    C3Luau.CreateTable(state, list.Count, 0);
                    for (int index = 0; index < list.Count; index++)
                    {
                        if (ReferenceEquals(list, values))
                        {
                            C3Luau.CreateTable(state, 0, 2);
                            C3Luau.Push(state, list[index].Field);
                            C3Luau.SetField(state, -2, C3Luau.Key("field"));
                            C3Luau.PushReference(state, list[index].Table);
                            C3Luau.SetField(state, -2, C3Luau.Key("value"));
                        }
                        else C3Luau.PushReference(state, list[index].Table);
                        C3Luau.SetIndex(state, -2, index + 1);
                    }
                }
                return 4;
            }, EntrySeconds, state => composed = C3Luau.Reference(state, -1));
            scripts.Read(stack =>
            {
                var read = new List<C3GeneratorDefinition>();
                C3Luau.SetTop(stack, 0);
                C3Luau.PushReference(stack, composed);
                int count = C3Luau.Length(stack, 1);
                for (int index = 1; index <= count; index++)
                {
                    C3Luau.SetTop(stack, 1);
                    C3Luau.GetIndex(stack, 1, index);
                    string id = TextField(stack, 2, "id") ?? string.Empty;
                    int Function(string name)
                    {
                        C3Luau.GetField(stack, 2, C3Luau.Key(name));
                        int function = C3Luau.Reference(stack, -1);
                        C3Luau.SetTop(stack, -2);
                        return function;
                    }
                    functions[id] = (Function("layout"), Function("generate"), Function("resolve"));
                    C3Luau.PushNil(stack);
                    C3Luau.SetField(stack, 2, C3Luau.Key("layout"));
                    C3Luau.PushNil(stack);
                    C3Luau.SetField(stack, 2, C3Luau.Key("generate"));
                    C3Luau.PushNil(stack);
                    C3Luau.SetField(stack, 2, C3Luau.Key("resolve"));
                    read.Add(C3LuaRecords.ReadC3GeneratorDefinition(stack, 2));
                }
                registered = read.ToArray();
            });
        }

        // The layout, generate and resolve functions of a registered generator.
        private (int Layout, int Generate, int Resolve) Functions(string id) => functions.TryGetValue(id, out (int, int, int) found)
            ? found
            : throw new C3LuaException($"No addon registered the map generator '{id}'.");

        // The generators the side's runtime of the game root with these
        // addons registered, in their order: Classic first.
        public static C3GeneratorDefinition[] Generators(string gameRoot, C3AddonSet addons,
            CancellationToken cancellationToken = default, CatalogGeneration? generation = null) =>
            UsingSide(gameRoot, addons, scripts => scripts.registered, cancellationToken, generation);

        internal static GeneratorForms LoadGeneratorForms(string gameRoot, C3AddonSet addons, CancellationToken cancellationToken)
        {
            C3ServerScripts scripts = Make(Key(gameRoot), addons,
                Path.Combine(C3GameInstallation.Builtin, C3LuaState.Vanilla), cancellationToken);
            try
            {
                scripts.generator!.PrepareForm();
                cancellationToken.ThrowIfCancellationRequested();
                return new GeneratorForms(scripts);
            }
            catch
            {
                scripts.Dispose();
                throw;
            }
        }

        // The presets own a loaded form runtime. A match can rent or take
        // the side's map-making runtime while a screen still uses this one.
        internal sealed class GeneratorForms : IDisposable
        {
            private readonly object gate = new();
            private C3ServerScripts? scripts;

            internal GeneratorForms(C3ServerScripts scripts)
            {
                this.scripts = scripts;
                Generators = scripts.registered;
            }

            internal C3GeneratorDefinition[] Generators { get; }

            internal C3GeneratorResolutionRow? Resolve(string id, IReadOnlyDictionary<string, string> settings,
                int players, string? changed, int most, CancellationToken cancellation)
            {
                lock (gate)
                {
                    if (scripts == null) return null;
                    scripts.generator!.Begin(null);
                    using var stop = scripts.host!.CancelWith(cancellation);
                    try { return scripts.Resolve(id, settings, players, changed, most); }
                    catch (C3LuaException exception)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        throw (Exception?)scripts.generator.Refusal ?? new InvalidDataException(exception.Message, exception);
                    }
                    finally { scripts.host.Collect(false); }
                }
            }

            public void Dispose()
            {
                lock (gate)
                {
                    scripts?.Dispose();
                    scripts = null;
                }
            }
        }

        private static string Key(string gameRoot) => Path.GetFullPath(gameRoot.Trim());

        private static (SidePool? Side, C3ServerScripts Scripts) RentSide(string key, C3AddonSet addons,
            CancellationToken cancellationToken, CatalogGeneration? generation)
        {
            string stamp = addons.ContentStamp();
            cancellationToken.ThrowIfCancellationRequested();
            SidePool? side = null;
            C3ServerScripts? idle = null, retired = null;
            lock (Sides)
            {
                // A catalog load can reach the pool after a reset. It gets
                // a private runtime even if the new side has the same addons.
                if (generation == null || generation == catalogGeneration)
                {
                    if (!Sides.TryGetValue(key, out SidePool? current) || !current.Matches(addons, stamp))
                    {
                        if (current != null) retired = RemoveIdle(current);
                        Sides[key] = current = new SidePool(addons, stamp);
                    }
                    side = current;
                    idle = RemoveIdle(side);
                }
            }
            retired?.Dispose();
            return (side, idle ?? Make(key, addons, Path.Combine(C3GameInstallation.Builtin, C3LuaState.Vanilla), cancellationToken));
        }

        // A match takes only an idle runtime, so it never waits for a side's Luau call.
        private static C3ServerScripts? TakeIdle(string key, C3AddonSet addons)
        {
            string stamp = addons.ContentStamp();
            lock (Sides)
                return Sides.TryGetValue(key, out SidePool? side) && side.Matches(addons, stamp) ? RemoveIdle(side) : null;
        }

        private static C3ServerScripts? RemoveIdle(SidePool side)
        {
            C3ServerScripts? idle = side.Idle;
            side.Idle = null;
            return idle;
        }

        private static void ReturnSide(string key, SidePool side, C3ServerScripts scripts)
        {
            C3ServerScripts? retired = scripts;
            lock (Sides)
            {
                if (Sides.TryGetValue(key, out SidePool? current) && current == side)
                {
                    retired = side.Idle;
                    side.Idle = scripts;
                }
            }
            retired?.Dispose();
        }

        // The catalog loader disposes these after releasing its own lock.
        internal static C3ServerScripts?[] ResetSidePools()
        {
            lock (Sides)
            {
                C3ServerScripts?[] idle = Sides.Values.Select(RemoveIdle).ToArray();
                Sides.Clear();
                catalogGeneration = new CatalogGeneration();
                return idle;
            }
        }

        private static T UsingSide<T>(string gameRoot, C3AddonSet addons, Func<C3ServerScripts, T> run,
            CancellationToken cancellationToken, CatalogGeneration? generation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string key = Key(gameRoot);
            (SidePool? side, C3ServerScripts scripts) = RentSide(key, addons, cancellationToken, generation);
            T result;
            try
            {
                using (scripts.host!.CancelWith(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    result = run(scripts);
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (C3LuaException exception)
            {
                GeneratorRefusal? refusal = scripts.generator!.Refusal;
                scripts.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                throw (Exception?)refusal ?? new InvalidDataException(exception.Message, exception);
            }
            catch
            {
                scripts.Dispose();
                throw;
            }
            if (side == null) scripts.Dispose();
            else ReturnSide(key, side, scripts);
            return result;
        }

        // Runs a generator's function in the side's runtime of the game root.
        private static T Generating<T>(string gameRoot, C3AddonSet addons, C3GeneratorFileReader? files,
            Func<C3ServerScripts, T> run, CancellationToken cancellationToken, CatalogGeneration? generation) =>
            UsingSide(gameRoot, addons, scripts =>
            {
                scripts.generator!.Begin(files);
                cancellationToken.ThrowIfCancellationRequested();
                T result = run(scripts);
                scripts.host!.Collect(false);
                return result;
            }, cancellationToken, generation);

        // addons: the addons whose generators may run; files, the
        // generator's data where a test's game differs from the installed one.
        public static GeneratedMap Generate(string gameRoot, C3AddonSet addons, C3GeneratorRun run,
            C3GeneratorFileReader? files = null, CancellationToken cancellationToken = default, CatalogGeneration? generation = null) =>
            Generating(gameRoot, addons, files, scripts =>
            {
                GeneratedMap? map = null;
                scripts.host!.Call(scripts.Functions(run.Generator).Generate, run.Push, GenerationSeconds,
                    stack => map = run.Read(stack, scripts.generator!));
                cancellationToken.ThrowIfCancellationRequested();
                // Release the match map's generation data before another
                // caller can take the runtime and start using it.
                if (run.Start != null)
                {
                    scripts.generator!.Free();
                    scripts.host.Collect(true);
                }
                return map!;
            }, cancellationToken, generation);

        // What a generator's settings form makes of map settings (the
        // generator's resolve, host/gen/form): changed, the setting the
        // player just changed; most, the most start points a map may have.
        public static C3GeneratorResolutionRow Resolve(string gameRoot, C3AddonSet addons, string generator,
            IReadOnlyDictionary<string, string> settings, int players, string? changed, int most,
            CancellationToken cancellationToken, CatalogGeneration generation) =>
            Generating(gameRoot, addons, null, scripts => scripts.Resolve(generator, settings, players, changed, most),
                cancellationToken, generation);

        private C3GeneratorResolutionRow Resolve(string generator, IReadOnlyDictionary<string, string> settings,
            int players, string? changed, int most)
        {
            C3GeneratorResolutionRow resolved = default;
            host!.Call(Functions(generator).Resolve, stack =>
            {
                C3Luau.CreateTable(stack, 0, 4);
                C3Luau.CreateTable(stack, settings.Count, 0);
                int at = 0;
                foreach ((string key, string value) in settings)
                {
                    C3Luau.CreateTable(stack, 0, 2);
                    C3Luau.Push(stack, key);
                    C3Luau.SetField(stack, -2, C3Luau.Key("key"));
                    C3Luau.Push(stack, value);
                    C3Luau.SetField(stack, -2, C3Luau.Key("value"));
                    C3Luau.SetIndex(stack, -2, ++at);
                }
                C3Luau.SetField(stack, -2, C3Luau.Key("settings"));
                C3Luau.PushNumber(stack, players);
                C3Luau.SetField(stack, -2, C3Luau.Key("players"));
                if (changed == null) C3Luau.PushNil(stack);
                else C3Luau.Push(stack, changed);
                C3Luau.SetField(stack, -2, C3Luau.Key("changed"));
                C3Luau.PushNumber(stack, most);
                C3Luau.SetField(stack, -2, C3Luau.Key("most"));
                return 1;
            }, GenerationSeconds, stack => resolved = C3LuaRecords.ReadC3GeneratorResolutionRow(stack, -1));
            return resolved;
        }

        // The start points a setup's players get, without a map.
        public static IReadOnlyList<GeneratorVector2> Layout(string gameRoot, C3AddonSet addons, C3GeneratorRun run,
            C3GeneratorFileReader? files = null, CatalogGeneration? generation = null) =>
            Generating(gameRoot, addons, files, scripts =>
            {
                IReadOnlyList<GeneratorVector2>? points = null;
                scripts.host!.Call(scripts.Functions(run.Generator).Layout, run.Push, GenerationSeconds,
                    stack => points = C3GeneratorRun.Points(stack, run.Parameters.Players));
                return points!;
            }, default, generation);
    }
}
