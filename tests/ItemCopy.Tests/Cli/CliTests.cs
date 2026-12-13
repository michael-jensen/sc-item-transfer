using ItemCopy.Cli;
using ItemCopy.Config;
using ItemCopy.Pipeline;

namespace ItemCopy.Tests.Cli;

public class OptionsTests
{
    [Fact]
    public void Parses_run_with_all_options()
    {
        var options = Options.Parse(["run", "jobs/a.json", "--yes", "--confirm-env", "prod", "--dry-run", "--env-file", "x.env", "--timeout", "90s", "--verbose", "--skip-path-check"]);

        Assert.Equal(new Options(Command.Run, "jobs/a.json", true, "prod", true, "x.env", TimeSpan.FromSeconds(90), true, true), options);
    }

    [Theory]
    [InlineData(new string[0], Command.Help)]
    [InlineData(new[] { "--help" }, Command.Help)]
    [InlineData(new[] { "run", "a.json", "-h" }, Command.Help)]
    [InlineData(new[] { "--version" }, Command.Version)]
    public void Recognises_help_and_version(string[] args, Command expected)
    {
        Assert.Equal(expected, Options.Parse(args).Command);
    }

    [Theory]
    [InlineData(new[] { "copy", "a.json" }, "Unknown command")]
    [InlineData(new[] { "run" }, "Missing job file")]
    [InlineData(new[] { "run", "a.json", "b.json" }, "Only one job file")]
    [InlineData(new[] { "run", "a.json", "--force" }, "Unknown option")]
    [InlineData(new[] { "run", "a.json", "--timeout" }, "needs a value")]
    [InlineData(new[] { "run", "a.json", "--confirm-env", "--yes" }, "needs a value")]
    public void Rejects_bad_arguments(string[] args, string expected)
    {
        var ex = Assert.Throws<ConfigException>(() => Options.Parse(args));
        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData("90s", 90)]
    [InlineData("30m", 1800)]
    [InlineData("1.5h", 5400)]
    [InlineData("2H", 7200)]
    public void Parses_durations(string text, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), Options.ParseDuration(text));
    }

    [Theory]
    [InlineData("30")]
    [InlineData("0m")]
    [InlineData("10d")]
    [InlineData("abc")]
    public void Rejects_bad_durations(string text)
    {
        Assert.Throws<ConfigException>(() => Options.ParseDuration(text));
    }
}

public class ConfirmationTests
{
    private static (Ui Ui, StringWriter Output) MakeUi(string input = "", bool interactive = true)
    {
        var output = new StringWriter();
        return (new Ui(output, new StringReader(input), interactive, verbose: false, color: false), output);
    }

    private static Options Run(bool yes = false, string? confirmEnv = null) => new(Command.Run, "a.json", yes, confirmEnv);

    [Theory]
    [InlineData("y\n", true)]
    [InlineData("YES\n", true)]
    [InlineData("n\n", false)]
    [InlineData("\n", false)]
    [InlineData("", false)]
    public void Unprotected_destination_asks_y_n(string input, bool expected)
    {
        var (ui, _) = MakeUi(input);
        Assert.Equal(expected, Confirmation.Confirm(Run(), "SIT", isProtected: false, ui));
    }

    [Fact]
    public void Yes_skips_prompt_for_unprotected_destination()
    {
        var (ui, output) = MakeUi(interactive: false);
        Assert.True(Confirmation.Confirm(Run(yes: true), "SIT", isProtected: false, ui));
        Assert.DoesNotContain("Proceed", output.ToString());
    }

    [Fact]
    public void Non_interactive_without_yes_aborts()
    {
        var (ui, _) = MakeUi("y\n", interactive: false);
        Assert.False(Confirmation.Confirm(Run(), "SIT", isProtected: false, ui));
    }

    [Theory]
    [InlineData("prod\n", true)]
    [InlineData("PROD\n", true)]
    [InlineData("y\n", false)]
    [InlineData("sit\n", false)]
    public void Protected_destination_requires_typing_name(string input, bool expected)
    {
        var (ui, _) = MakeUi(input);
        Assert.Equal(expected, Confirmation.Confirm(Run(), "PROD", isProtected: true, ui));
    }

    [Fact]
    public void Yes_alone_does_not_skip_protected_confirmation()
    {
        var (ui, _) = MakeUi(interactive: false);
        Assert.False(Confirmation.Confirm(Run(yes: true), "PROD", isProtected: true, ui));
    }

    [Theory]
    [InlineData("prod", true)]
    [InlineData("sit", false)]
    public void Confirm_env_must_match_protected_destination(string confirmEnv, bool expected)
    {
        var (ui, _) = MakeUi(interactive: false);
        Assert.Equal(expected, Confirmation.Confirm(Run(yes: true, confirmEnv: confirmEnv), "PROD", isProtected: true, ui));
    }
}

public class ReportTests
{
    private static readonly SitecoreEnvironment Dev = new("DEV", "dev.test", "id", "secret");
    private static readonly SitecoreEnvironment Sit = new("SIT", "sit.test", "id", "secret");
    private readonly StringWriter _output = new();

    private Ui Ui => new(_output, TextReader.Null, interactive: false, verbose: false, color: false);

    [Theory]
    [InlineData(TransferScope.SingleItem, MergeStrategy.OverrideExistingItem, "replaces or adds this item; its children aren't touched")]
    [InlineData(TransferScope.SingleItem, MergeStrategy.KeepExistingItem, "adds this item if it's missing; otherwise changes nothing")]
    [InlineData(TransferScope.SingleItem, MergeStrategy.OverrideExistingTree, "deletes this item and all its descendants, then adds back only the item")]
    [InlineData(TransferScope.ItemAndDescendants, MergeStrategy.OverrideExistingItem, "replaces or adds every item in the subtree; keeps items that exist only in the destination")]
    [InlineData(TransferScope.ItemAndDescendants, MergeStrategy.KeepExistingItem, "adds missing items in the subtree; existing items stay as they are")]
    [InlineData(TransferScope.ItemAndDescendants, MergeStrategy.OverrideExistingTree, "deletes the destination subtree, then writes the source subtree in its place")]
    public void Plan_says_under_each_item_what_it_does_to_the_destination(TransferScope scope, MergeStrategy merge, string effect)
    {
        var job = new Job("DEV", "SIT", "master",
        [
            new JobItem("/sitecore/content/Home", scope, merge),
            new JobItem("/sitecore/content/Footer", TransferScope.SingleItem, MergeStrategy.KeepExistingItem),
        ]);

        Report.Plan(job, Dev, Sit, destinationProtected: false, [], Ui);

        var lines = _output.ToString().Split(Environment.NewLine);
        var home = Array.FindIndex(lines, l => l.EndsWith("  /sitecore/content/Home"));
        Assert.Equal($"     {effect}", lines[home + 1]);
        var footer = Array.FindIndex(lines, l => l.EndsWith("  /sitecore/content/Footer"));
        Assert.Equal("     adds this item if it's missing; otherwise changes nothing", lines[footer + 1]);
    }

    [Fact]
    public void Summary_explains_a_load_that_was_still_running_when_the_run_stopped()
    {
        var item = new ItemResult(new JobItem("/sitecore/content/Home", TransferScope.ItemAndDescendants, MergeStrategy.OverrideExistingItem), Guid.NewGuid())
        {
            Outcome = ItemOutcome.Unknown,
            UnfinishedLoad = "contentTransfer-a.raif",
            LoadTransferId = "consumed.20261002 010005 1.abc",
        };
        item.Blobs.Add("contentTransfer-a.raif");
        Report.Summary(new RunResult([item], cancelled: true), Dev, Sit, Ui);

        var text = _output.ToString();
        Assert.Contains("UNKNOWN  /sitecore/content/Home", text);
        Assert.Contains("SIT was still loading contentTransfer-a.raif (load ID consumed.20261002 010005 1.abc)", text);
        Assert.Contains("contentTransfer-a.raif (wait for its load to finish before deleting it)", text);
    }

    [Fact]
    public void Summary_explains_that_kept_items_are_not_counted_as_written()
    {
        var kept = new ItemResult(new JobItem("/sitecore/content/Home", TransferScope.ItemAndDescendants, MergeStrategy.KeepExistingItem), Guid.NewGuid())
        {
            Outcome = ItemOutcome.Ok,
            TotalItems = 1046,
            TransferredItems = 312,
        };
        var overridden = new ItemResult(new JobItem("/sitecore/content/Footer", TransferScope.SingleItem, MergeStrategy.OverrideExistingItem), Guid.NewGuid())
        {
            Outcome = ItemOutcome.Ok,
            TotalItems = 1,
            TransferredItems = 1,
        };

        Report.Summary(new RunResult([kept, overridden], cancelled: false), Dev, Sit, Ui);

        var lines = _output.ToString().Split(Environment.NewLine);
        Assert.Contains("  OK       /sitecore/content/Home  (312/1046 item(s) written; existing items kept aren't counted)", lines);
        Assert.Contains("  OK       /sitecore/content/Footer  (1/1 item(s) written)", lines);
    }

    [Theory]
    [InlineData(false, "Nothing was copied. Fix the job and try again, or add --skip-path-check if you're sure it's right.")]
    [InlineData(true, "Fix the job and try again, or add --skip-path-check if you're sure it's right.")]
    public void Path_problems_say_the_job_cannot_run_and_what_to_do(bool dryRun, string advice)
    {
        Report.PathProblems("jobs/a.json", ["'/sitecore/content/Typo' doesn't exist in DEV's master database."], dryRun, Ui);

        var lines = _output.ToString().Split(Environment.NewLine);
        Assert.EndsWith("] ERROR: jobs/a.json can't run as written:", lines[0]);
        Assert.Equal("  - '/sitecore/content/Typo' doesn't exist in DEV's master database.", lines[1]);
        Assert.Equal("", lines[2]);
        Assert.Equal(advice, lines[3]);
    }

    [Fact]
    public void Dry_run_summary_lists_item_counts_and_failures()
    {
        var ok = new ItemResult(new JobItem("/sitecore/content/Home", TransferScope.ItemAndDescendants, MergeStrategy.OverrideExistingItem), Guid.NewGuid())
        {
            Outcome = ItemOutcome.Ok,
            TotalItems = 1046,
        };
        var failed = new ItemResult(new JobItem("/sitecore/content/Typo", TransferScope.SingleItem, MergeStrategy.OverrideExistingItem), Guid.NewGuid())
        {
            Outcome = ItemOutcome.Failed,
            Error = "DEV reported the export as Failed.",
        };
        Report.DryRun(new RunResult([ok, failed], cancelled: false), Dev, Sit, Ui);

        var lines = _output.ToString().Split(Environment.NewLine);
        Assert.Contains("Dry run: nothing was written to SIT.", lines);
        Assert.Contains("  1046 item(s)  /sitecore/content/Home", lines);
        Assert.Contains("        FAILED  /sitecore/content/Typo", lines);
        Assert.Contains("                DEV reported the export as Failed.", lines);
    }

    [Theory]
    [InlineData(10, "about 1 min")]          // 2.5s
    [InlineData(1046, "about 5 min")]        // 261.5s = 4.4 min
    [InlineData(74060, "about 5 h 9 min")]   // 18515s = 308.6 min
    public void Dry_run_estimates_how_long_the_load_will_take(int items, string estimate)
    {
        var first = new ItemResult(new JobItem("/sitecore/content/Home", TransferScope.ItemAndDescendants, MergeStrategy.OverrideExistingItem), Guid.NewGuid())
        {
            Outcome = ItemOutcome.Ok,
            TotalItems = items - 4,
        };
        var second = new ItemResult(new JobItem("/sitecore/content/Footer", TransferScope.SingleItem, MergeStrategy.OverrideExistingItem), Guid.NewGuid())
        {
            Outcome = ItemOutcome.Ok,
            TotalItems = 4,
        };

        Report.DryRun(new RunResult([first, second], cancelled: false), Dev, Sit, Ui);

        Assert.Contains($"Loading {items} item(s) will take {estimate}", _output.ToString());
    }
}
