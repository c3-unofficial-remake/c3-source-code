// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityEngine;

namespace C3Runtime
{
    // A value that is never printed or logged.
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class C3SecretAttribute : Attribute
    {
    }

    // A value a parent passes its child process; c3.json and the
    // environment can't set it.
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class C3CommandLineOnlyAttribute : Attribute
    {
    }

    // Inclusive bounds the binder checks.
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class C3RangeAttribute : Attribute
    {
        public C3RangeAttribute(int minimum, int maximum)
        {
            Minimum = minimum;
            Maximum = maximum;
        }

        public int Minimum { get; }
        public int Maximum { get; }
    }

    // What the process was given: its command line, its C3_ environment and
    // its files, lowest first: the build's c3.default.json, the per-user
    // c3.json, then c3.json beside the executable or at -c3-config.
    public sealed class C3ConfigSources
    {
        public const string DefaultsName = "c3.default.json";
        public const string FileName = "c3.json";

        public C3ConfigSources(C3CommandLine commandLine, IReadOnlyDictionary<string, string> environment,
            string? fileText, string filePath, string? defaultsText = null, string defaultsPath = "",
            string? userText = null, string userPath = "")
        {
            CommandLine = commandLine;
            Environment = environment;
            FilePath = filePath;
            DefaultsPath = defaultsPath;
            UserPath = userPath;
            File = fileText == null ? null : Parse(fileText, filePath);
            Defaults = defaultsText == null ? null : Parse(defaultsText, defaultsPath);
            User = userText == null ? null : Parse(userText, userPath);
        }

        public C3CommandLine CommandLine { get; }
        public IReadOnlyDictionary<string, string> Environment { get; }
        public JObject? File { get; }
        public string FilePath { get; }
        // What a build ships: every c3.json overrides it key by key.
        public JObject? Defaults { get; }
        public string DefaultsPath { get; }
        // c3.json in the user's config directory, under the one beside the
        // executable: it survives updates and read-only installs.
        public JObject? User { get; }
        public string UserPath { get; }

        // The highest file that sets a key, or null when none does.
        public string? FileNaming(string key)
        {
            if (Sets(File, key)) return FilePath;
            if (Sets(User, key)) return UserPath;
            return Sets(Defaults, key) ? DefaultsPath : null;
        }

        private static bool Sets(JObject? file, string key) =>
            file != null && file.TryGetValue(key, out JToken? token) && token.Type != JTokenType.Null;

        private static JObject Parse(string text, string path)
        {
            JObject file;
            try
            {
                file = JObject.Parse(text);
            }
            catch (JsonReaderException exception)
            {
                throw new C3CommandLineException(C3Config.ConfigArgument, $"{path} is not a JSON object: {exception.Message}");
            }

            // Players' files outlive builds: a key a build dropped or never
            // knew is skipped, not fatal.
            foreach (JProperty property in file.Properties())
            {
                if (!C3Config.FileTypes.Any(type => C3Config.Options(type).Any(option =>
                        option.Key == property.Name && !option.CommandLineOnly)))
                    Debug.LogWarning($"{path} has an unknown key \"{property.Name}\"; it is ignored.");
            }

            return file;
        }
#if UNITY_EDITOR
        // The per-worktree C3 project settings, between c3.json and the environment.
        internal JObject? EditorSettings { get; set; }
#endif

        internal static C3ConfigSources Load(C3CommandLine commandLine, C3ConfigPaths paths, JObject? editorSettings)
        {
            var environment = new Dictionary<string, string>();
            foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && key.StartsWith("C3_", StringComparison.Ordinal) && entry.Value is string value)
                    environment[key] = value;
            }

            C3ConfigSources sources = Lookup.Of(commandLine, paths).Load(commandLine, environment);
#if UNITY_EDITOR
            sources.EditorSettings = editorSettings;
#endif
            return sources;
        }

        // Where each file is looked up. -c3-config replaces both c3.json
        // files; the build's defaults stay under it.
        internal sealed class Lookup
        {
            public Lookup(C3CommandLine commandLine, string applicationDirectory, string bundledDirectory,
                string? userDirectory)
            {
                bool named = commandLine.Has(C3Config.ConfigArgument);
                Defaults = Path.Combine(bundledDirectory, DefaultsName);
                User = named || userDirectory == null ? null : Path.Combine(userDirectory, FileName);
                File = named
                    ? Path.GetFullPath(commandLine.Required(C3Config.ConfigArgument))
                    : Path.Combine(applicationDirectory, FileName);
            }

            public string Defaults { get; }
            public string? User { get; }
            public string File { get; }

            public static Lookup Of(C3CommandLine commandLine, C3ConfigPaths paths) =>
                new(commandLine, paths.ApplicationDirectory, paths.BundledDirectory, paths.UserDirectory);

            public C3ConfigSources Load(C3CommandLine commandLine, IReadOnlyDictionary<string, string> environment)
            {
                if (commandLine.Has(C3Config.ConfigArgument) && !System.IO.File.Exists(File))
                    throw new C3CommandLineException(C3Config.ConfigArgument, $"{C3Config.ConfigArgument} {File} does not exist.");
                return new C3ConfigSources(commandLine, environment, Read(File), File, Read(Defaults), Defaults,
                    User == null ? null : Read(User), User ?? string.Empty);
            }

            private static string? Read(string path) => System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
        }

        // The command line alone, as a parent hands it to its child.
        public static C3ConfigSources CommandLineOnly(C3CommandLine commandLine) =>
            new(commandLine, new Dictionary<string, string>(), null, string.Empty);
    }

    // Where the process reads and writes its files. Captured on the main
    // thread; configuration is also read from workers.
    public readonly struct C3ConfigPaths
    {
        // The Windows package's player folder, under the launcher's.
        public const string PlayerFolder = "game";

        public C3ConfigPaths(string applicationDirectory, string bundledDirectory, string? userDirectory,
            string? appImage, C3UserData userData)
        {
            ApplicationDirectory = applicationDirectory;
            BundledDirectory = bundledDirectory;
            UserDirectory = userDirectory;
            AppImage = appImage;
            UserData = userData;
        }

        // The directory c3.json is read from by default and runtime files are
        // written to: the executable's, the project's in the editor, the one
        // holding the bundle on macOS or the AppImage on Linux.
        public string ApplicationDirectory { get; }

        // Where a build ships c3.default.json: the
        // application directory, or the player bundle's Contents/Resources on
        // macOS, so a Mac release is one signed app. Read-only.
        public string BundledDirectory { get; }

        // The per-user c3.json's directory; null in the editor, which reads
        // only its project's files, and when the platform names none.
        public string? UserDirectory { get; }

        // The AppImage this player runs from, or null. Its mount lives only
        // as long as the process the image started, so a relaunch or a child
        // server that may outlive this process starts the image again.
        public string? AppImage { get; }

        public C3UserData UserData { get; }

        public C3ConfigPaths With(C3UserData userData) =>
            new(ApplicationDirectory, BundledDirectory, UserDirectory, AppImage, userData);

        // userData: null is the user's own (C3UserData.ForUser).
        public static C3ConfigPaths Detect(C3CommandLine commandLine, C3UserData? userData = null)
        {
            string? userDirectory = null;
            string? appImage = null;
#if UNITY_EDITOR
            string applicationDirectory = Directory.GetParent(Application.dataPath)?.FullName
                ?? throw new DirectoryNotFoundException("Application directory was not found");
            string bundledDirectory = applicationDirectory;
#elif UNITY_STANDALONE_OSX
            userDirectory = C3Config.UserConfigDirectory(Application.platform, System.Environment.GetEnvironmentVariable);
            // macOS can report a bundle-relative argv[0] after changing the working directory.
            DirectoryInfo bundle = Directory.GetParent(Application.dataPath)
                ?? throw new DirectoryNotFoundException("Application bundle was not found");
            DirectoryInfo? containerContents = bundle.Parent?.Parent;
            if (bundle.Name == "C3Server.app" && bundle.Parent?.Name == "Helpers" &&
                containerContents?.Name == "Contents" && containerContents.Parent is { } playerBundle &&
                playerBundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                // The embedded server reads the same config and bundled files as its parent player.
                bundle = playerBundle;
            }
            string applicationDirectory = bundle.Parent?.FullName
                ?? throw new DirectoryNotFoundException("Application bundle directory was not found");
            string bundledDirectory = System.IO.Path.Combine(bundle.FullName, "Contents", "Resources");
#else
            userDirectory = C3Config.UserConfigDirectory(Application.platform, System.Environment.GetEnvironmentVariable);
            string executable = commandLine.Executable;
            string applicationDirectory = executable.Length == 0
                ? throw new DirectoryNotFoundException("Application executable was not found")
                : System.IO.Path.GetDirectoryName(executable)
                    ?? throw new DirectoryNotFoundException("Application directory was not found");
#if UNITY_STANDALONE_WIN
            // A package keeps the player in its game folder so the launcher
            // is the one executable in the folder the user sees, which holds
            // c3.json and c3.default.json.
            if (string.Equals(System.IO.Path.GetFileName(applicationDirectory), C3ConfigPaths.PlayerFolder, StringComparison.OrdinalIgnoreCase))
                applicationDirectory = System.IO.Path.GetDirectoryName(applicationDirectory)
                    ?? throw new DirectoryNotFoundException("Package directory was not found");
#endif
            string bundledDirectory = applicationDirectory;
#if UNITY_STANDALONE_LINUX
            // Inside an AppImage the executable sits in its read-only mount
            // ($APPDIR); c3.json and runtime files go beside the image file.
            appImage = C3Config.AppImageOf(applicationDirectory, System.Environment.GetEnvironmentVariable, C3Config.RealPath);
            if (appImage != null)
                applicationDirectory = System.IO.Path.GetDirectoryName(appImage)
                    ?? throw new DirectoryNotFoundException("AppImage directory was not found");
#endif
#endif
            return new C3ConfigPaths(applicationDirectory, bundledDirectory, userDirectory, appImage,
                userData ?? C3UserData.ForUser());
        }
    }

    // Binds attribute-described classes: defaults, then
    // c3.json, the environment (`C3_GAME_ROOT`, `__` nesting) and the command
    // line (`-c3-game-root`), merged into one JObject and read with ToObject.
    // An instance is the process's configuration, bound on first use.
    public sealed class C3Config
    {
        public const string HelpArgument = "-c3-help";
        public const string ConfigArgument = "-c3-config";

        // The classes c3.json may configure; C3DevFlags is per-launch.
        internal static readonly IReadOnlyList<Type> FileTypes = new[] { typeof(C3ServerConfig), typeof(C3MatchInput) };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Type[] HelpTypes = { typeof(C3ServerConfig), typeof(C3MatchInput), typeof(C3DevFlags) };

        private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            Converters = { new StringEnumConverter(new KebabCaseNamingStrategy()) { AllowIntegerValues = false } }
        });

        [C3ProcessShared("a pure function of the type, cached")]
        private static readonly Dictionary<Type, IReadOnlyList<Option>> OptionsByType = new();
        private readonly object gate = new();
        private readonly C3ConfigPaths paths;
        private C3CommandLine commandLine;
        private C3ConfigSources? sources;
        private C3ServerConfig? server;
        private C3MatchInput? match;
        private C3DevFlags? dev;

        public C3Config(C3CommandLine commandLine, C3ConfigPaths paths)
        {
            this.commandLine = commandLine;
            this.paths = paths;
        }

#if UNITY_EDITOR
        public const string GameRootPreference = "C3.GameRoot";
        private readonly C3EditorPreferences? editorPreferences;
        private string editorGameRoot = string.Empty;

        // editorGameRoot is the preference's value when the config is built.
        public C3Config(C3CommandLine commandLine, C3ConfigPaths paths, C3EditorPreferences editorPreferences,
            string editorGameRoot)
            : this(commandLine, paths)
        {
            this.editorPreferences = editorPreferences;
            this.editorGameRoot = editorGameRoot;
        }

        // Per-worktree editor override.
        public string EditorGameRoot
        {
            get
            {
                lock (gate) return editorGameRoot;
            }
            set
            {
                editorPreferences?.Set(GameRootPreference, value);
                lock (gate) editorGameRoot = value;
                Reset();
            }
        }
#endif

        public C3CommandLine CommandLine
        {
            get
            {
                lock (gate) return commandLine;
            }
        }

        public C3ConfigSources Sources
        {
            get
            {
                lock (gate)
                {
                    if (sources != null) return sources;
                    JObject? editorSettings = null;
#if UNITY_EDITOR
                    // The set editor settings as a configuration source.
                    editorSettings = new JObject();
                    if (!string.IsNullOrWhiteSpace(editorGameRoot)) editorSettings["gameRoot"] = editorGameRoot;
#endif
                    return sources = C3ConfigSources.Load(commandLine, paths, editorSettings);
                }
            }
        }

        public C3ServerConfig Server
        {
            get
            {
                lock (gate) return server ??= Bind<C3ServerConfig>(Sources);
            }
        }

        public C3MatchInput Match
        {
            get
            {
                lock (gate) return match ??= Bind<C3MatchInput>(Sources);
            }
        }

        public C3DevFlags Dev
        {
            get
            {
                lock (gate) return dev ??= Bind<C3DevFlags>(Sources);
            }
        }

        public C3ConfigPaths Paths => paths;
        public string ApplicationDirectory => paths.ApplicationDirectory;
        public string BundledDirectory => paths.BundledDirectory;
        public string? UserDirectory => paths.UserDirectory;
        public string? AppImage => paths.AppImage;

        // A standby server's command line comes later, on its stdin
        // (C3ServerProcess.Begin); it binds on next use.
        public void Replace(IReadOnlyList<string> arguments)
        {
            lock (gate) commandLine = C3CommandLine.Parse(arguments);
            Reset();
        }

        // Binds again on next use, after an editor setting changed.
        public void Reset()
        {
            lock (gate)
            {
                sources = null;
                server = null;
                match = null;
                dev = null;
            }
        }

        // A parent hands its child server the whole match input on the
        // command line; then none of it comes from an inherited c3.json or
        // environment.
        public static bool NamesMatchInput(C3CommandLine commandLine) =>
            Options(typeof(C3MatchInput)).Any(option => commandLine.Has(option.Argument));

        public static T Bind<T>(C3ConfigSources sources) where T : new()
        {
            IReadOnlyList<Option> options = Options(typeof(T));
            JObject merged = JObject.FromObject(new T(), Serializer);
            var origins = new Dictionary<string, string>();
            bool lowerSources = typeof(T) != typeof(C3MatchInput) || !NamesMatchInput(sources.CommandLine);
            if (lowerSources && FileTypes.Contains(typeof(T)))
            {
                Merge(merged, origins, sources.Defaults, $"in {sources.DefaultsPath}", options);
                Merge(merged, origins, sources.User, $"in {sources.UserPath}", options);
                Merge(merged, origins, sources.File, $"in {sources.FilePath}", options);
#if UNITY_EDITOR
                Merge(merged, origins, sources.EditorSettings, "in Project Settings > C3", options);
#endif
            }

            if (lowerSources)
            {
                foreach ((string variable, string value) in sources.Environment)
                {
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    string[] path = variable["C3_".Length..].Split("__");
                    Option? option = options.FirstOrDefault(candidate =>
                        candidate.Variable == "C3_" + path[0] && !candidate.CommandLineOnly);
                    if (option == null) continue;
                    origins[option.Key] = variable;
                    SetFromEnvironment(merged, option, path, value, variable);
                }
            }

            foreach (Option option in options)
            {
                if (!sources.CommandLine.Has(option.Argument)) continue;
                origins[option.Key] = option.Argument;
                merged[option.Key] = FromCommandLine(option, sources.CommandLine.All(option.Argument));
            }

            foreach (Option option in options)
            {
                if (option.Shape == Shape.Queries &&
                    (merged[option.Key] is not JArray items || items.Any(item => item is not JObject)))
                    throw new C3CommandLineException(option.Argument,
                        $"{Origin(option.Key, origins.GetValueOrDefault(option.Key, option.Key))} is invalid: expected an array of non-null objects.");
            }

            T bound;
            try
            {
                bound = merged.ToObject<T>(Serializer)!;
            }
            catch (JsonException exception) when (exception is JsonSerializationException or JsonReaderException)
            {
                string key = Path(exception).Split('.', '[')[0];
                Option? option = options.FirstOrDefault(candidate => candidate.Key == key);
                string origin = origins.GetValueOrDefault(key, key);
                throw new C3CommandLineException(option?.Argument ?? ConfigArgument,
                    $"{Origin(key, origin)} is invalid: {exception.Message.Split(". Path")[0]}.");
            }

            foreach (Option option in options)
            {
                if (option.Range is { } range && option.Property.GetValue(bound) is int value &&
                    (value < range.Minimum || value > range.Maximum))
                    throw new C3CommandLineException(option.Argument,
                        $"{Origin(option.Key, origins.GetValueOrDefault(option.Key, option.Key))} must be a whole number from {range.Minimum} to {range.Maximum}.");
            }

            return bound;
        }

        public string Help() => Help(CommandLine, paths);

        public static string Help(C3CommandLine commandLine, C3ConfigPaths paths)
        {
            StringBuilder builder = new();
            builder.AppendLine("C3 settings: -c3-<name> arguments, C3_<NAME> environment variables (__ nests) and c3.json keys.");
            builder.AppendLine("The command line wins over the environment, which wins over these files, the last first:");
            C3ConfigSources.Lookup lookup = C3ConfigSources.Lookup.Of(commandLine, paths);
            void File(string path, string what) =>
                builder.AppendLine($"  {path} ({what}{(System.IO.File.Exists(path) ? string.Empty : ", not found")})");
            File(lookup.Defaults, "the build's defaults");
            if (lookup.User != null) File(lookup.User, "per user");
            File(lookup.File, commandLine.Has(ConfigArgument) ? ConfigArgument : "beside the executable");
            builder.AppendLine($"{ConfigArgument} <path> replaces both c3.json files. Errors name the file a value came from.");
            builder.AppendLine("Query values are URL-encoded key=value&... on the command line and JSON objects elsewhere;");
            builder.AppendLine("a list repeats its singular argument. When the command line names any match input, c3.json");
            builder.AppendLine("and the environment supply none of it. Development flags are not read from c3.json.");
            builder.AppendLine("C3 match --help lists the reports a match file exports.");
            foreach (Type type in HelpTypes)
            {
                object defaults = Activator.CreateInstance(type);
                builder.AppendLine();
                builder.AppendLine(type.GetCustomAttribute<DescriptionAttribute>()?.Description ?? type.Name);
                foreach (Option option in Options(type))
                {
                    builder.AppendLine();
                    string form = option.Shape switch
                    {
                        Shape.Query => " (query)",
                        Shape.Queries => " (repeated query)",
                        Shape.Values => " (repeated)",
                        _ => string.Empty
                    };
                    builder.AppendLine(option.CommandLineOnly
                        ? $"  {option.Argument}{form}"
                        : $"  {option.Argument}, {option.Variable}{(FileTypes.Contains(type) ? $", \"{option.Key}\"" : string.Empty)}{form}");
                    builder.AppendLine($"      {option.Property.GetCustomAttribute<DescriptionAttribute>()?.Description}");
                    if (option.Property.IsDefined(typeof(C3SecretAttribute))) builder.AppendLine("      Secret: never printed or logged.");
                    string defaultText = DefaultText(option.Property.GetValue(defaults));
                    if (defaultText.Length != 0) builder.AppendLine($"      Default: {defaultText}");
                }
            }

            return builder.ToString();
        }

        // -c3- arguments and C3_ variables no setting has: a retired name
        // must not pass unnoticed (an old launch line would start the
        // process as something else).
        public static IReadOnlyList<string> UnknownArguments(C3CommandLine commandLine)
        {
            var known = new HashSet<string>(HelpTypes.SelectMany(Options).Select(option => option.Argument),
                StringComparer.OrdinalIgnoreCase) { HelpArgument, ConfigArgument };
            return commandLine.Keys.Select(key => "-" + key)
                .Where(argument => argument.StartsWith("-c3-", StringComparison.OrdinalIgnoreCase) && !known.Contains(argument))
                .ToArray();
        }

        public static IReadOnlyList<string> UnknownVariables(IEnumerable<string> variables)
        {
            var known = new HashSet<string>(HelpTypes.SelectMany(Options).Select(option => option.Variable), StringComparer.Ordinal);
            return variables.Where(variable => !known.Contains(variable.Split("__")[0])).ToArray();
        }

        // A URL-encoded `key=value&...` item, as match arguments use them.
        public static Dictionary<string, string> ReadQuery(string text)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (text.Length == 0) return values;
            foreach (string field in text.Split('&'))
            {
                string[] pair = field.Split('=');
                if (pair.Length != 2 || pair[0].Length == 0)
                    throw new FormatException("A match argument field needs a key and value.");
                string encoded = pair[1];
                for (int index = 0; index < encoded.Length; index++)
                {
                    if (encoded[index] is '&' or '|' or ';' or ',' or '=')
                        throw new FormatException($"The value of '{pair[0]}' must percent-encode separators.");
                    if (encoded[index] != '%') continue;
                    if (index + 2 >= encoded.Length || !Uri.IsHexDigit(encoded[index + 1]) || !Uri.IsHexDigit(encoded[index + 2]))
                        throw new FormatException($"Invalid percent-encoding for '{pair[0]}'.");
                    index += 2;
                }
                if (!values.TryAdd(pair[0], Uri.UnescapeDataString(encoded)))
                    throw new FormatException($"Duplicate match argument key '{pair[0]}'.");
            }
            return values;
        }

        internal static IReadOnlyList<Option> Options(Type type)
        {
            lock (OptionsByType)
            {
                if (OptionsByType.TryGetValue(type, out IReadOnlyList<Option> options)) return options;
                options = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.IsDefined(typeof(JsonPropertyAttribute)))
                    .Select(property => new Option(property))
                    .ToArray();
                OptionsByType.Add(type, options);
                return options;
            }
        }

        // $APPIMAGE when the executable is inside that image's mount, $APPDIR,
        // or null. Both sides compare resolved: a symlinked TMPDIR can spell
        // the mount two ways.
        internal static string? AppImageOf(string executableDirectory, Func<string, string?> variable,
            Func<string, string> resolve)
        {
            string? image = variable("APPIMAGE");
            string? mount = variable("APPDIR");
            if (string.IsNullOrEmpty(image) || !image.StartsWith("/", StringComparison.Ordinal) ||
                string.IsNullOrEmpty(mount)) return null;
            string directory = resolve(executableDirectory).TrimEnd('/');
            string root = resolve(mount).TrimEnd('/');
            return directory == root || directory.StartsWith(root + "/", StringComparison.Ordinal) ? image : null;
        }

#if UNITY_STANDALONE_LINUX && !UNITY_EDITOR
        internal static string RealPath(string path)
        {
            try
            {
                if (C3Platform.RealPath(path) is { } resolved) return resolved;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
            }

            return System.IO.Path.GetFullPath(path);
        }
#endif

        // %APPDATA%\C3 on Windows, ~/Library/Application Support/C3 on macOS,
        // $XDG_CONFIG_HOME/c3 or ~/.config/c3 elsewhere; null without the
        // variable that roots it.
        internal static string? UserConfigDirectory(RuntimePlatform platform, Func<string, string?> variable)
        {
            static string? Under(string? root, params string[] parts) =>
                string.IsNullOrEmpty(root) || !System.IO.Path.IsPathRooted(root)
                    ? null
                    : System.IO.Path.Combine(parts.Prepend(root).ToArray());

            switch (platform)
            {
                case RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsServer or RuntimePlatform.WindowsEditor:
                    return Under(variable("APPDATA"), "C3");
                case RuntimePlatform.OSXPlayer or RuntimePlatform.OSXServer or RuntimePlatform.OSXEditor:
                    return Under(variable("HOME"), "Library", "Application Support", "C3");
                default:
                    // The XDG spec ignores a relative XDG_CONFIG_HOME.
                    return Under(variable("XDG_CONFIG_HOME"), "c3") ?? Under(variable("HOME"), ".config", "c3");
            }
        }

        private static void Merge(JObject merged, Dictionary<string, string> origins, JObject? source, string where,
            IReadOnlyList<Option> options)
        {
            if (source == null) return;
            foreach (Option option in options)
            {
                if (option.CommandLineOnly) continue;
                if (!source.TryGetValue(option.Key, out JToken? token) || token == null || token.Type == JTokenType.Null) continue;
                merged[option.Key] = token.DeepClone();
                origins[option.Key] = $"\"{option.Key}\" {where}";
            }
        }

        // C3_MAP__SEED sets one map key, C3_SLOTS__0__NATION one field of
        // the first slot; a whole query or list is JSON.
        private static void SetFromEnvironment(JObject merged, Option option, string[] path, string value, string variable)
        {
            if (path.Length == 1)
            {
                if (option.Shape == Shape.Scalar)
                {
                    merged[option.Key] = option.IsFlag ? FlagValue(value) : value;
                    return;
                }

                try
                {
                    merged[option.Key] = JToken.Parse(value);
                }
                catch (JsonReaderException exception)
                {
                    throw new C3CommandLineException(option.Argument, $"{variable} is not JSON: {exception.Message}");
                }

                return;
            }

            if (option.Shape == Shape.Query && path.Length == 2)
            {
                if (merged[option.Key] is not JObject query) merged[option.Key] = query = new JObject();
                query[EnvironmentKey(path[1])] = value;
                return;
            }

            if (option.Shape == Shape.Queries && path.Length == 3 &&
                int.TryParse(path[1], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                if (merged[option.Key] is not JArray items) merged[option.Key] = items = new JArray();
                while (items.Count <= index) items.Add(new JObject());
                ((JObject)items[index])[EnvironmentKey(path[2])] = value;
                return;
            }

            throw new C3CommandLineException(option.Argument, $"{variable} names no value of {option.Key}.");
        }

        private static JToken FromCommandLine(Option option, IReadOnlyList<string> values)
        {
            try
            {
                return option.Shape switch
                {
                    Shape.Query => JObject.FromObject(ReadQuery(values[^1])),
                    Shape.Queries => new JArray(values.Select(value => JObject.FromObject(ReadQuery(value)))),
                    Shape.Values => new JArray(values),
                    _ when option.IsFlag => FlagValue(values[^1]),
                    _ => new JValue(values[^1])
                };
            }
            catch (FormatException exception)
            {
                throw new C3CommandLineException(option.Argument, $"{option.Argument}: {exception.Message}");
            }
        }

        // A bare flag is on; 0 and false turn it off.
        private static JValue FlagValue(string text) =>
            new(text != "0" && !text.Equals("false", StringComparison.OrdinalIgnoreCase));

        private static string EnvironmentKey(string segment) => segment.ToLowerInvariant().Replace('_', '-');

        private static string Origin(string key, string origin) => origin == key ? $"\"{key}\"" : origin;

        private static string Path(JsonException exception) => exception switch
        {
            JsonSerializationException serialization => serialization.Path ?? string.Empty,
            JsonReaderException reader => reader.Path ?? string.Empty,
            _ => string.Empty
        };

        private static string DefaultText(object? value) => value switch
        {
            null => string.Empty,
            string text => text,
            bool flag => flag ? "on" : string.Empty,
            Enum choice => new KebabCaseNamingStrategy().GetPropertyName(choice.ToString(), false),
            ICollection collection => collection.Count == 0 ? string.Empty : JToken.FromObject(value, Serializer).ToString(Formatting.None),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };

        internal enum Shape : byte
        {
            Scalar,
            Query,
            Queries,
            Values
        }

        // One property: `"gameRoot"` is `-c3-game-root` and `C3_GAME_ROOT`; a
        // list `"slots"` or `"addons"` repeats its singular argument, `-c3-slot`.
        internal sealed class Option
        {
            public Option(PropertyInfo property)
            {
                Property = property;
                Key = property.GetCustomAttribute<JsonPropertyAttribute>().PropertyName ?? property.Name;
                Type type = property.PropertyType;
                Shape = type == typeof(Dictionary<string, string>) ? Shape.Query
                    : type == typeof(List<Dictionary<string, string>>) ? Shape.Queries
                    : type == typeof(List<string>) ? Shape.Values
                    : Shape.Scalar;
                IsFlag = type == typeof(bool);
                string kebab = new KebabCaseNamingStrategy().GetPropertyName(Key, false);
                Argument = "-c3-" + (Shape is Shape.Queries or Shape.Values ? kebab.TrimEnd('s') : kebab);
                Variable = "C3_" + kebab.Replace('-', '_').ToUpperInvariant();
                Range = property.GetCustomAttribute<C3RangeAttribute>();
                CommandLineOnly = property.IsDefined(typeof(C3CommandLineOnlyAttribute));
            }

            public PropertyInfo Property { get; }
            public string Key { get; }
            public Shape Shape { get; }
            public bool IsFlag { get; }
            public string Argument { get; }
            public string Variable { get; }
            public C3RangeAttribute? Range { get; }
            public bool CommandLineOnly { get; }
        }
    }

    // The keyed tables (map settings, rules, slot and player fields)
    // as string maps: JSON numbers keep their digits, true and false read as
    // on and off.
    public sealed class C3KeyedValuesConverter : JsonConverter<Dictionary<string, string>>
    {
        public override Dictionary<string, string>? ReadJson(JsonReader reader, Type objectType,
            Dictionary<string, string>? existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null) return null;
            JToken token = JToken.Load(reader);
            if (token is not JObject query) throw new JsonSerializationException("Expected an object.");
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JProperty property in query.Properties())
            {
                values[property.Name] = property.Value.Type switch
                {
                    JTokenType.String or JTokenType.Integer or JTokenType.Float =>
                        Convert.ToString(((JValue)property.Value).Value, CultureInfo.InvariantCulture) ?? string.Empty,
                    JTokenType.Boolean => (bool)property.Value ? "on" : "off",
                    _ => throw new JsonSerializationException($"\"{property.Name}\" must be a string, a number, true or false.")
                };
            }

            return values;
        }

        public override void WriteJson(JsonWriter writer, Dictionary<string, string>? value, JsonSerializer serializer)
        {
            if (value == null)
            {
                writer.WriteNull();
                return;
            }

            writer.WriteStartObject();
            foreach ((string key, string text) in value)
            {
                writer.WritePropertyName(key);
                writer.WriteValue(text);
            }

            writer.WriteEndObject();
        }
    }
}
