using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReviewQueue;

namespace ReviewQueueTool;

/// <summary>Everything the command line touches outside itself, so tests can give it fakes.</summary>
public sealed class CliHost
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public TextReader In { get; init; } = Console.In;
    public Func<string, string?> Env { get; init; } = Config.Environment;
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
}

/// <summary>review-queue: a review queue's items from the command line. Exit codes: 0 done; 1 failed; 2 settings or
/// arguments.</summary>
public static class Cli
{
    public const string Prog = "review-queue";

    private const string Usage = "usage: review-queue [-h] [--version] [--config CONFIG] {add,replace,update,list,done,config} ...";

    // Explicit "\n" throughout (a raw literal would take the .cs file's line endings).
    public const string Help =
        Usage + "\n\n" +
        "review-queue: the items background tools leave for a person (or an assistant's next session) to look at and\n" +
        "clear, in one JSON file every writer locks and replaces whole (background-tools-lib's ReviewQueue).\n\n" +
        "    review-queue add SOURCE TYPE     add an item; the same one twice is kept once. Prints its id\n" +
        "        --field KEY=VALUE            a text field (repeatable)\n" +
        "        --fields JSON                fields as a JSON object (- reads it from standard input)\n" +
        "    review-queue replace SOURCE      a source's items are its current state: drop them, add these\n" +
        "        --items JSON                 a JSON list of objects, each with a type (- for standard input)\n" +
        "    review-queue update SOURCE       set fields on the source's items that match. Prints how many\n" +
        "        --match JSON --set JSON      both JSON objects\n" +
        "    review-queue list                the items by source, oldest first, with what to do with each ([guide]),\n" +
        "                                     how many are older than stale_days, and [show]'s notes\n" +
        "        --source S                   only this source's\n" +
        "        --json                       as JSON, each with its guide\n" +
        "    review-queue done ID|SOURCE...   remove items by id, or all of a source's\n" +
        "        --older-than DAYS            and those added more than DAYS ago: with --source S (that source's)\n" +
        "                                     or --all-sources (every source's), one of which is needed\n" +
        "    review-queue config              create the settings file (if missing) and say where it is\n\n" +
        "options:\n" +
        "  -h, --help       show this help message and exit\n" +
        "  --version        show program's version number and exit\n" +
        "  --config CONFIG  settings file (default %APPDATA%\\review-queue\\config.toml)\n";

    private static readonly string[] Commands = ["add", "replace", "update", "list", "done", "config"];

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    internal sealed class Options
    {
        public string? Config, Fields, Items, Match, Set, Source;
        public string Command = "";
        public List<string> Args = [];
        public List<string> FieldPairs = [];
        public bool Json, AllSources;
        public int? OlderThan;
    }

    private sealed class ArgumentsException(string message) : Exception(message);

    public static int Run(IReadOnlyList<string> argv, CliHost? host = null)
    {
        host ??= new CliHost();
        Options options;
        try
        {
            var parsed = Parse(argv, host);
            if (parsed is null)
                return 0;
            options = parsed;
        }
        catch (ArgumentsException error)
        {
            host.Err.WriteLine(Usage);
            host.Err.WriteLine($"{Prog}: error: {error.Message}");
            return 2;
        }

        try
        {
            if (options.Command == "config")
            {
                host.Out.WriteLine(ReviewQueueTool.Config.CreateDefault(options.Config ?? host.Env(ReviewQueueTool.Config.EnvConfig), host.Env));
                return 0;
            }
            var config = ReviewQueueTool.Config.Load(options.Config, host.Env);
            var queue = new QueueFile(config.File, config.Lock, clock: host.Now);
            return options.Command switch
            {
                "add" => Add(queue, options, host),
                "replace" => Replace(queue, options, host),
                "update" => Update(queue, options, host),
                "list" => List(config, queue, options, host),
                _ => Done(queue, options, host),
            };
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error)
        {
            host.Err.WriteLine($"{error.GetType().Name}: {error.Message}");
            return 1;
        }
    }

    private static int Add(QueueFile queue, Options options, CliHost host)
    {
        var fields = options.Fields is { } json ? Object(Input(json, host), "--fields") : [];
        foreach (var pair in options.FieldPairs)
        {
            var at = pair.IndexOf('=', StringComparison.Ordinal);
            if (at < 1)
                throw new UsageException($"--field takes KEY=VALUE, not '{pair}'.");
            fields[pair[..at]] = pair[(at + 1)..];
        }
        host.Out.WriteLine(queue.Add(options.Args[0], options.Args[1], fields));
        return 0;
    }

    private static int Replace(QueueFile queue, Options options, CliHost host)
    {
        var text = options.Items is { } json ? Input(json, host) : throw new UsageException("replace needs --items, a JSON list (or [] to clear the source).");
        if (Parse(text, "--items") is not JsonArray list)
            throw new UsageException("--items should be a JSON list of objects.");
        var items = new List<ReviewItem>();
        foreach (var node in list)
        {
            if (node is not JsonObject item || item["type"] is not JsonValue type || !type.TryGetValue<string>(out var name) || name.Length == 0)
                throw new UsageException("Each of --items should be an object with a type.");
            var fields = (JsonObject)item.DeepClone();
            fields.Remove("type");
            items.Add(new ReviewItem(name, fields));
        }
        foreach (var id in queue.Replace(options.Args[0], items))
            host.Out.WriteLine(id);
        return 0;
    }

    private static int Update(QueueFile queue, Options options, CliHost host)
    {
        var match = Object(options.Match ?? throw new UsageException("update needs --match, a JSON object."), "--match");
        var set = Object(options.Set ?? throw new UsageException("update needs --set, a JSON object."), "--set");
        host.Out.WriteLine(queue.Update(options.Args[0], match, set).ToString(CultureInfo.InvariantCulture));
        return 0;
    }

    private static int List(Config config, QueueFile queue, Options options, CliHost host)
    {
        var items = queue.Items(options.Source).OrderBy(i => Text(i["source"]), StringComparer.Ordinal).ThenBy(i => Text(i["added"]), StringComparer.Ordinal).ToList();
        if (options.Json)
        {
            var array = new JsonArray();
            foreach (var item in items)
            {
                var copy = (JsonObject)item.DeepClone();
                copy["guide"] = config.GuideFor(Text(item["source"]), Text(item["type"]));
                array.Add((JsonNode)copy);
            }
            host.Out.WriteLine(Write(array));
            return 0;
        }
        if (items.Count == 0)
            host.Out.WriteLine("Nothing in the queue.");
        var shown = new HashSet<string>();
        var cutoff = host.Now().AddDays(-config.StaleDays);
        foreach (var group in items.GroupBy(i => Text(i["source"])))
        {
            var old = group.Count(i => DateTime.TryParse(Text(i["added"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at < cutoff);
            host.Out.WriteLine($"## {group.Key} ({group.Count()})" + (old > 0 ? $": {old} older than {Span(config.StaleDays)}, probably stale" : ""));
            foreach (var item in group)
            {
                var type = Text(item["type"]);
                var guide = config.GuideFor(group.Key, type);
                if (guide.Length > 0 && shown.Add(guide))
                    host.Out.WriteLine($"   ({type}) {guide}");
                var added = Text(item["added"]);
                var title = Text(item["title"]);
                if (title.Length > 110)
                    title = title[..107].TrimEnd() + "...";
                var notes = config.Show.Select(s => Note(item, s.Key, s.Value)).Where(n => n is not null).ToList();
                host.Out.WriteLine($"  [{Text(item["id"])}] {(added.Length >= 10 ? added[..10] : added)}  {type,-16} {title}" +
                                   (notes.Count > 0 ? $"  ({string.Join("; ", notes)})" : ""));
            }
        }
        return 0;
    }

    private static int Done(QueueFile queue, Options options, CliHost host)
    {
        var ids = new List<string>(options.Args);
        if (options.OlderThan is { } days)
        {
            var cutoff = host.Now().AddDays(-days);
            ids.AddRange(queue.Items(options.Source)
                .Where(i => DateTime.TryParse(Text(i["added"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var added) && added < cutoff)
                .Select(i => Text(i["id"])));
        }
        if (ids.Count == 0)
        {
            host.Out.WriteLine("0 item(s) done");
            return 0;
        }
        // 0.2.0: say which ids and sources matched nothing (a mistyped id used to look like an empty success).
        var present = queue.Items();
        var unknown = options.Args.Where(a => !present.Any(i => Text(i["id"]) == a || Text(i["source"]) == a)).ToList();
        var count = queue.Done(ids);
        host.Out.WriteLine($"{count} item(s) done" + (unknown.Count > 0 ? $"; not found: {string.Join(", ", unknown)}" : ""));
        return unknown.Count > 0 && count == 0 ? 1 : 0;
    }

    /// <summary>"two weeks" for 14, "10 days" for 10.</summary>
    internal static string Span(int days) => days switch
    {
        1 => "a day",
        7 => "a week",
        14 => "two weeks",
        21 => "three weeks",
        28 => "four weeks",
        _ => $"{days} days",
    };

    /// <summary>A [show] note for an item: its template with {count} (a list's or table's size) or {value} filled
    /// in, when the field is there and not empty, false, 0 or null; otherwise null.</summary>
    internal static string? Note(JsonObject item, string field, string template)
    {
        var node = item[field];
        var (empty, count, value) = node switch
        {
            null => (true, 0, ""),
            JsonArray a => (a.Count == 0, a.Count, a.Count.ToString(CultureInfo.InvariantCulture)),
            JsonObject o => (o.Count == 0, o.Count, o.Count.ToString(CultureInfo.InvariantCulture)),
            JsonValue v when v.GetValueKind() == JsonValueKind.False => (true, 0, "false"),
            JsonValue v when v.GetValueKind() == JsonValueKind.True => (false, 1, "true"),
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => (v.ToJsonString() == "0", 0, v.ToJsonString()),
            JsonValue v => (Text(v).Length == 0, 0, Text(v)),
            _ => (true, 0, ""),
        };
        return empty ? null : template.Replace("{count}", count.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{value}", value, StringComparison.Ordinal);
    }

    private static string Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString() ?? "";

    /// <summary>A JSON argument, or standard input when it's "-".</summary>
    private static string Input(string value, CliHost host) => value == "-" ? host.In.ReadToEnd() : value;

    private static JsonNode? Parse(string text, string what)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException error)
        {
            throw new UsageException($"{what} isn't JSON: {error.Message}");
        }
    }

    private static JsonObject Object(string text, string what) =>
        Parse(text, what) as JsonObject ?? throw new UsageException($"{what} should be a JSON object.");

    internal static string Write(JsonNode node)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            node.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static Options? Parse(IReadOnlyList<string> argv, CliHost host)
    {
        var options = new Options();
        var i = 0;
        for (; i < argv.Count && argv[i].StartsWith('-'); i++)
        {
            var arg = argv[i];
            if (arg is "-h" or "--help")
            {
                host.Out.Write(Help);
                return null;
            }
            if (arg == "--version")
            {
                host.Out.WriteLine(Version);
                return null;
            }
            if (arg == "--config")
            {
                if (++i >= argv.Count)
                    throw new ArgumentsException("argument --config: expected one argument");
                options.Config = argv[i];
            }
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
                options.Config = arg["--config=".Length..];
            else
                throw new ArgumentsException($"unrecognized arguments: {arg}");
        }
        if (i >= argv.Count)
            throw new ArgumentsException("the following arguments are required: command");
        options.Command = argv[i++];
        if (!Commands.Contains(options.Command))
            throw new ArgumentsException($"argument command: invalid choice: '{options.Command}' (choose from {string.Join(", ", Commands.Select(c => $"'{c}'"))})");

        string Value(string name, ref int at, string arg)
        {
            if (arg.StartsWith(name + "=", StringComparison.Ordinal))
                return arg[(name.Length + 1)..];
            if (++at >= argv.Count)
                throw new ArgumentsException($"argument {name}: expected one argument");
            return argv[at];
        }

        for (; i < argv.Count; i++)
        {
            var arg = argv[i];
            var name = arg.Split('=', 2)[0];
            switch (options.Command, name)
            {
                case (_, "-h" or "--help"):
                    host.Out.Write(Help);
                    return null;
                case ("add", "--field"):
                    options.FieldPairs.Add(Value(name, ref i, arg));
                    break;
                case ("add", "--fields"):
                    options.Fields = Value(name, ref i, arg);
                    break;
                case ("replace", "--items"):
                    options.Items = Value(name, ref i, arg);
                    break;
                case ("update", "--match"):
                    options.Match = Value(name, ref i, arg);
                    break;
                case ("update", "--set"):
                    options.Set = Value(name, ref i, arg);
                    break;
                case ("list" or "done", "--source"):
                    options.Source = Value(name, ref i, arg);
                    break;
                case ("list", "--json"):
                    options.Json = true;
                    break;
                case ("done", "--all-sources"):
                    options.AllSources = true;
                    break;
                case ("done", "--older-than"):
                    var text = Value(name, ref i, arg);
                    options.OlderThan = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var days)
                        ? days : throw new ArgumentsException($"argument --older-than: expected a number of days, not '{text}'");
                    break;
                default:
                    if (arg.StartsWith('-') && arg != "-")
                        throw new ArgumentsException($"unrecognized arguments: {arg}");
                    options.Args.Add(arg);
                    break;
            }
        }
        var (min, max, what) = options.Command switch
        {
            "add" => (2, 2, "source, type"),
            "replace" or "update" => (1, 1, "source"),
            "done" => (options.OlderThan is null ? 1 : 0, 1000, "id or source"),
            _ => (0, 0, ""),
        };
        if (options.Args.Count < min)
            throw new ArgumentsException($"the following arguments are required: {what}");
        if (options.Args.Count > max)
            throw new ArgumentsException($"unrecognized arguments: {string.Join(" ", options.Args.Skip(max))}");
        // 0.2.0: --older-than alone cleared every source's old items, items waiting on a person included.
        if (options.OlderThan is not null && options.Source is null && !options.AllSources)
            throw new ArgumentsException("--older-than needs --source S (that source's items) or --all-sources (every source's)");
        if (options.AllSources && options.Source is not null)
            throw new ArgumentsException("--all-sources and --source can't be used together");
        return options;
    }
}
