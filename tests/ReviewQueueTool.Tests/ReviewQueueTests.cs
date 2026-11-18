using System.Text.Json.Nodes;

namespace ReviewQueueTool.Tests;

/// <summary>review-queue on a temporary queue file and settings.</summary>
public sealed class ReviewQueueTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "review-queue-tests-" + Guid.NewGuid().ToString("N"));
    private DateTime now = new(2026, 11, 18, 10, 0, 0);

    private const string Settings = """
        [review]
        file = "queue/pending.json"
        lock = "review-queue-tests"

        [guide]
        "preps/prep" = "Say which preps are ready."
        ev = "Raise each question."
        """;

    public ReviewQueueTests()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "config.toml"), Settings.Replace("review-queue-tests", "rq-" + Guid.NewGuid().ToString("N")[..8]));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch (IOException)
        {
        }
    }

    private string QueueFile => Path.Combine(dir, "queue", "pending.json");

    private (int Code, string Out, string Err) RunWith(string? stdin, params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Path.Combine(dir, "config.toml"), .. args],
            new CliHost { Out = output, Err = errors, In = new StringReader(stdin ?? ""), Env = _ => null, Now = () => now });
        return (code, output.ToString(), errors.ToString());
    }

    private (int Code, string Out, string Err) Run(params string[] args) => RunWith(null, args);

    private JsonArray Items => JsonNode.Parse(File.ReadAllText(QueueFile))!["items"]!.AsArray();

    [Fact]
    public void Ids_are_the_ones_pending_py_gave()
    {
        // Computed by the EA's tools/pending.py _id(), 18 Nov 2026.
        Assert.Equal("b83a70a1\n", Run("add", "preps", "prep", "--fields",
            """{"title": "Weekly 1-2-1 - Ben, Thu 12 Nov 08:45", "files": ["meetings/preps/2026-11-12-ben-prep.md"]}""").Out);
        Assert.Equal("a9f228cf\n", RunWith("""{"title": "Kurt catch-up — 18 Nov", "path": "meetings/catch-ups/kurt-donoghue/2026-11-18.md", "summary_needed": true, "dictation": [], "n": 3}""", "add", "transcripts", "transcript", "--fields", "-").Out);
        Assert.Equal("67a99c5e\n", Run("add", "ev", "question", "--field", "title=Wed 18 Nov: work plan says office, no Travel block").Out);
        Assert.Equal("67a99c5e\n", Run("add", "ev", "question", "--field", "title=Wed 18 Nov: work plan says office, no Travel block").Out);
        Assert.Equal(3, Items.Count);   // the same item twice is kept once
        Assert.Equal("2026-11-18T10:00:00", (string?)Items[0]!["added"]);
    }

    [Fact]
    public void Replace_makes_a_sources_items_its_current_state()
    {
        Run("add", "ev", "question", "--field", "title=old");
        Run("add", "preps", "prep", "--field", "title=keep");
        var (code, output, _) = RunWith("""[{"type": "question", "title": "a"}, {"type": "booked", "title": "b", "date": "2026-11-26"}]""", "replace", "ev", "--items", "-");
        Assert.Equal(0, code);
        Assert.Equal(2, output.Trim().Split('\n').Length);
        Assert.Equal(["keep", "a", "b"], Items.Select(i => (string?)i!["title"]));
        Run("replace", "ev", "--items", "[]");
        Assert.Equal(["keep"], Items.Select(i => (string?)i!["title"]));
        Assert.Contains("an object with a type", Run("replace", "ev", "--items", """[{"title": "x"}]""").Err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Update_sets_fields_on_matching_items_and_keeps_their_ids()
    {
        var id = Run("add", "transcripts", "transcript", "--fields", """{"path": "a.md", "title": "A"}""").Out.Trim();
        Run("add", "transcripts", "transcript", "--fields", """{"path": "b.md", "title": "B"}""");
        Assert.Equal("1\n", Run("update", "transcripts", "--match", """{"path": "a.md"}""", "--set", """{"summary_draft": "s.md"}""").Out);
        var a = Items.Single(i => (string?)i!["path"] == "a.md")!;
        Assert.Equal((id, "s.md"), ((string?)a["id"], (string?)a["summary_draft"]));
        Assert.Equal("0\n", Run("update", "transcripts", "--match", """{"path": "z.md"}""", "--set", """{"x": 1}""").Out);
    }

    [Fact]
    public void List_groups_by_source_with_each_guide_once_and_json_carries_the_guide()
    {
        Run("add", "preps", "prep", "--field", "title=Ben's 1:1");
        now = now.AddHours(1);
        Run("add", "preps", "prep", "--field", "title=Dan's 1:1");
        Run("add", "ev", "question", "--field", "title=Wed 18 Nov?");
        Run("add", "broadband", "review", "--field", "title=Nov");
        var output = Run("list").Out;
        Assert.Equal(
            "## broadband (1)\n" +
            $"  [{Items[3]!["id"]}] 2026-11-18  review           Nov\n" +
            "## ev (1)\n" +
            "   (question) Raise each question.\n" +
            $"  [{Items[2]!["id"]}] 2026-11-18  question         Wed 18 Nov?\n" +
            "## preps (2)\n" +
            "   (prep) Say which preps are ready.\n" +
            $"  [{Items[0]!["id"]}] 2026-11-18  prep             Ben's 1:1\n" +
            $"  [{Items[1]!["id"]}] 2026-11-18  prep             Dan's 1:1\n", output);
        var json = JsonNode.Parse(Run("list", "--json", "--source", "preps").Out)!.AsArray();
        Assert.Equal(["Say which preps are ready.", "Say which preps are ready."], json.Select(i => (string?)i!["guide"]));
        Assert.Equal("", (string?)JsonNode.Parse(Run("list", "--json", "--source", "broadband").Out)![0]!["guide"]);
        File.Delete(QueueFile);
        Assert.Equal("Nothing in the queue.\n", Run("list").Out);
    }

    [Fact]
    public void Done_removes_by_id_by_source_and_by_age()
    {
        var old = Run("add", "preps", "prep", "--field", "title=old").Out.Trim();
        now = now.AddDays(20);
        Run("add", "preps", "prep", "--field", "title=new");
        Run("add", "ev", "question", "--field", "title=q");
        Run("add", "transcripts", "transcript", "--field", "title=t");
        Assert.Equal("1 item(s) done\n", Run("done", "--older-than", "14", "--source", "preps").Out);
        Assert.DoesNotContain(Items, i => (string?)i!["id"] == old);
        Assert.Equal("1 item(s) done\n", Run("done", "ev").Out);
        var id = (string)Items.Single(i => (string?)i!["title"] == "t")!["id"]!;
        Assert.Equal("1 item(s) done; not found: nonesuch\n", Run("done", id, "nonesuch").Out);
        Assert.Equal(["new"], Items.Select(i => (string?)i!["title"]));
        Assert.Equal(2, Run("done").Code);
    }

    [Fact]
    public void Done_by_age_needs_a_source_or_all_sources_and_a_miss_changes_nothing()
    {
        Run("add", "broadband", "review", "--field", "title=CSV row to check");
        Run("add", "preps", "prep", "--field", "title=old prep");
        now = now.AddDays(20);
        var (code, _, err) = Run("done", "--older-than", "14");
        Assert.Equal(2, code);
        Assert.Contains("--older-than needs --source S", err);
        Assert.Equal(2, Run("done", "--older-than", "14", "--all-sources", "--source", "preps").Code);
        Assert.Equal(2, Items.Count);   // nothing went

        var written = File.GetLastWriteTimeUtc(QueueFile);
        var miss = Run("done", "abcd1234");
        Assert.Equal((1, "0 item(s) done; not found: abcd1234\n"), (miss.Code, miss.Out));
        Assert.Equal(written, File.GetLastWriteTimeUtc(QueueFile));   // not rewritten
        Assert.Equal("2 item(s) done\n", Run("done", "--older-than", "14", "--all-sources").Out);
    }

    [Fact]
    public void List_counts_stale_items_and_adds_shown_notes()
    {
        File.AppendAllText(Path.Combine(dir, "config.toml"),
            "\n[show]\ndictation = \"{count} dictation candidate(s)\"\nsummary_needed = \"summary not drafted yet\"\nmonth = \"for {value}\"\n");
        Run("add", "transcripts", "transcript", "--fields", """{"title": "A", "dictation": [{"line": 1}, {"line": 2}], "summary_needed": true}""");
        Run("add", "transcripts", "transcript", "--fields", """{"title": "B", "dictation": [], "summary_needed": false, "month": "2026-11"}""");
        now = now.AddDays(15);
        Run("add", "transcripts", "transcript", "--field", $"title={new string('x', 120)}");
        var output = Run("list").Out;
        Assert.Contains("## transcripts (3): 2 older than two weeks, probably stale\n", output);
        Assert.Contains(" A  (2 dictation candidate(s); summary not drafted yet)\n", output);
        Assert.Contains(" B  (for 2026-11)\n", output);
        Assert.Contains(new string('x', 107) + "...\n", output);
    }

    [Fact]
    public void A_base_file_can_supply_the_queue_and_bad_input_is_a_usage_error()
    {
        File.WriteAllText(Path.Combine(dir, "base.toml"), "[paths]\nQ = \"shared\"\n\n[review]\nfile = \"%Q%/review.json\"\nlock = \"rq-base-test\"\n");
        File.WriteAllText(Path.Combine(dir, "config.toml"), "base = \"base.toml\"\n\n[review]\n");
        Run("add", "x", "y", "--field", "title=z");
        Assert.True(File.Exists(Path.Combine(dir, "shared", "review.json")));

        Assert.Equal(2, Run("add", "x", "y", "--fields", "not json").Code);
        Assert.Contains("KEY=VALUE", Run("add", "x", "y", "--field", "novalue").Err);
        Assert.Contains("can't include id", Run("add", "x", "y", "--field", "id=1").Err);
        File.WriteAllText(Path.Combine(dir, "config.toml"), "[review]\nfile = \"q.json\"\ncolour = \"red\"\n");
        Assert.Contains("unknown setting 'colour'", Run("list").Err);
        File.WriteAllText(Path.Combine(dir, "config.toml"), "[guide]\nx = \"y\"\n");
        Assert.Contains("needs a [review] table", Run("list").Err);
    }
}
