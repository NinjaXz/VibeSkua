using System.Text.Json;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Manager.Avalonia.ViewModels;
using Skua.Shared.Avalonia.Services;
using Skua.Shared.Avalonia.ViewModels;

namespace Skua.Tests;

public class ProfileTests : IAsyncLifetime
{
    private readonly TestClient _client = TestClient.Instance;

    public Task InitializeAsync() => _client.ResetAsync();
    public Task DisposeAsync() => _client.ResetAsync();

    private static string Create(string script, string name) => ScriptOptionProfiles.Create(ScriptOptionProfiles.ScriptKey(script), name)!.Storage;

    private static void SaveOptions(string storage, string who) => File.WriteAllText(ScriptOptionProfiles.OptionsFile(storage), $"Options:who={who}\n");

    [Fact]
    public void Only_a_profile_of_the_script_resolves_and_the_rest_is_Default()
    {
        string a = TestEnvironment.WriteScript("A/Farm.cs"), b = TestEnvironment.WriteScript("B/Farm.cs");
        string profile = Create(a, "One");

        Assert.Equal(profile, ScriptOptionProfiles.Resolve(a, profile, out string? problem));
        Assert.Null(problem);
        Assert.Null(ScriptOptionProfiles.Resolve(a, "default", out problem));
        Assert.Null(problem);

        // Another script's profile, even one with the same file name
        Assert.Null(ScriptOptionProfiles.Resolve(b, profile, out problem));
        Assert.Contains("does not exist", problem);

        ScriptOptionProfiles.Delete(ScriptOptionProfiles.ScriptKey(a), profile);
        Assert.Null(ScriptOptionProfiles.Resolve(a, profile, out problem));
        Assert.Contains("does not exist", problem);
    }

    [Theory]
    [InlineData(@"..\Skua.settings")]
    [InlineData("../x")]
    [InlineData(@"C:\x")]
    [InlineData("C:x")]
    [InlineData("..")]
    [InlineData("a:stream")]
    public void A_value_outside_the_options_folder_is_never_used(string value)
    {
        string script = TestEnvironment.WriteScript("A/Farm.cs");
        // Also when the profiles file itself lists it
        File.WriteAllText(TestEnvironment.ProfilesFile, JsonSerializer.Serialize(new
        {
            Scripts = new Dictionary<string, object> { ["A/Farm.cs"] = new[] { new { Name = "Evil", Storage = value } } },
            Selections = new Dictionary<string, string>()
        }));

        Assert.Null(ScriptOptionProfiles.Resolve(script, value, out string? problem));
        Assert.NotNull(problem);
        Assert.Empty(ScriptOptionProfiles.GetProfiles("A/Farm.cs"));
        Assert.Throws<ArgumentException>(() => ScriptOptionProfiles.OptionsFile(value));
        ScriptOptionProfiles.Delete("A/Farm.cs", value);
        Assert.Null(new ScriptItemViewModel(script) { OptionsProfile = value }.Storage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ broken")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"Scripts":null,"Selections":null}""")]
    [InlineData("""{"Scripts":{"A/Farm.cs":null,"a/farm.cs":[null,{"Name":null,"Storage":null}]},"Selections":{"x|A/Farm.cs":null}}""")]
    public void A_malformed_profiles_file_does_not_fail_callers(string content)
    {
        string script = TestEnvironment.WriteScript("A/Farm.cs");
        File.WriteAllText(TestEnvironment.ProfilesFile, content);

        Assert.Empty(ScriptOptionProfiles.GetProfiles("A/Farm.cs"));
        Assert.Null(ScriptOptionProfiles.GetSelection("alice", "A/Farm.cs"));
        string created = Create(script, "One");
        Assert.Equal(created, ScriptOptionProfiles.Resolve(script, created));
    }

    [Fact]
    public void A_locked_profiles_file_resolves_to_Default_but_keeps_the_saved_choice()
    {
        string script = TestEnvironment.WriteScript("A/Farm.cs"), other = TestEnvironment.WriteScript("A/Other.cs");
        string profile = Create(script, "One");
        SaveOptions(profile, "one");
        ScriptOptionProfilePickerViewModel picker = new(null, profile);
        picker.SetScript(script, keepValue: true);

        using (new FileStream(TestEnvironment.ProfilesFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(ScriptOptionProfiles.Resolve(script, profile, out string? problem));
            Assert.Contains("could not be checked", problem);
            Assert.Null(ScriptOptionProfiles.Resolve(other, profile));
            picker.Refresh();
            Assert.Equal(profile, picker.Value);
        }
        Assert.Equal(profile, ScriptOptionProfiles.Resolve(script, profile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unreadable_profiles_file_never_gives_a_script_anothers_options(bool locked)
    {
        string a = TestEnvironment.WriteScript("A/Farm.cs"), b = TestEnvironment.WriteScript("B/Farm.cs");
        string profile = Create(a, "One");
        SaveOptions(profile, "one");
        string saved = File.ReadAllText(TestEnvironment.ProfilesFile);

        if (!locked)
            File.WriteAllText(TestEnvironment.ProfilesFile, "{ broken");
        using (locked ? new FileStream(TestEnvironment.ProfilesFile, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            foreach (string script in new[] { a, b })
            {
                Assert.Null(ScriptOptionProfiles.Resolve(script, profile, out string? problem));
                Assert.Contains("could not be checked", problem);
            }
        }

        // Failing to read it changed neither the list nor the profile's options
        Assert.Equal(locked ? saved : "{ broken", File.ReadAllText(TestEnvironment.ProfilesFile));
        Assert.True(File.Exists(ScriptOptionProfiles.OptionsFile(profile)));
        File.WriteAllText(TestEnvironment.ProfilesFile, saved);
        Assert.Equal(profile, ScriptOptionProfiles.Resolve(a, profile));
        Assert.Null(ScriptOptionProfiles.Resolve(b, profile));
    }

    private static void SaveLegacyProfile(string fileName, string storage) =>
        File.WriteAllText(TestEnvironment.ProfilesFile, JsonSerializer.Serialize(new
        {
            Scripts = new Dictionary<string, object> { [fileName] = new[] { new { Name = "Legacy", Storage = storage } } },
        }));

    [Fact]
    public void Scripts_with_the_same_file_name_keep_separate_profiles_and_none_claims_a_legacy_one()
    {
        string a = TestEnvironment.WriteScript("TwinsA/Twin.cs"), b = TestEnvironment.WriteScript("TwinsB/Twin.cs");
        string keyA = ScriptOptionProfiles.ScriptKey(a), keyB = ScriptOptionProfiles.ScriptKey(b);
        SaveLegacyProfile("Twin.cs", "Profile_Twin_legacy");

        Assert.Empty(ScriptOptionProfiles.GetProfiles(keyA));
        Assert.Empty(ScriptOptionProfiles.GetProfiles(keyB));
        string one = Create(a, "One"), two = Create(b, "One");
        Assert.Equal(one, Assert.Single(ScriptOptionProfiles.GetProfiles(keyA)).Storage);
        Assert.Equal(two, Assert.Single(ScriptOptionProfiles.GetProfiles(keyB)).Storage);

        ScriptOptionProfiles.Delete(keyA, "Profile_Twin_legacy");
        ScriptOptionProfiles.Delete(keyA, one);
        Assert.Empty(ScriptOptionProfiles.GetProfiles(keyA));
        Assert.Equal(two, Assert.Single(ScriptOptionProfiles.GetProfiles(keyB)).Storage);
        Assert.Contains("Profile_Twin_legacy", File.ReadAllText(TestEnvironment.ProfilesFile));

        // "Several scripts" is remembered: looking again would now find a single owner.
        File.Delete(b);
        ScriptOptionProfiles.Delete(keyB, two);
        File.WriteAllText(TestEnvironment.ProfilesFile, File.ReadAllText(TestEnvironment.ProfilesFile).Replace("TwinsA/Twin.cs", "Gone.cs"));
        Assert.Empty(ScriptOptionProfiles.GetProfiles(keyA));
    }

    [Fact]
    public void The_only_script_with_a_file_name_takes_over_its_legacy_profile()
    {
        string script = TestEnvironment.WriteScript("Single/OnlyOne.cs");
        string key = ScriptOptionProfiles.ScriptKey(script);
        SaveLegacyProfile("OnlyOne.cs", "Profile_OnlyOne_legacy");

        Assert.Equal("Profile_OnlyOne_legacy", ScriptOptionProfiles.Resolve(script, "Profile_OnlyOne_legacy"));
        Create(script, "New");
        Assert.Equal(["Legacy", "New"], ScriptOptionProfiles.GetProfiles(key).Select(p => p.Name));
        Assert.Empty(ScriptOptionProfiles.GetProfiles("OnlyOne.cs"));
    }

    [Fact]
    public void Remembered_choices_are_kept_per_account_and_per_script()
    {
        string a = TestEnvironment.WriteScript("A/Farm.cs"), b = TestEnvironment.WriteScript("B/Farm.cs");
        string one = Create(a, "One"), two = Create(a, "Two");
        ScriptOptionProfiles.SetSelection("alice", "A/Farm.cs", one);
        ScriptOptionProfiles.SetSelection("bob", "A/Farm.cs", two);

        Assert.Equal(one, ScriptOptionProfiles.GetSelection("Alice ", "A/Farm.cs"));
        Assert.Equal(two, ScriptOptionProfiles.GetSelection("bob", "A/Farm.cs"));
        Assert.Null(ScriptOptionProfiles.GetSelection("carol", "A/Farm.cs"));
        Assert.Null(ScriptOptionProfiles.GetSelection("alice", ScriptOptionProfiles.ScriptKey(b)));

        ScriptOptionProfiles.Delete("A/Farm.cs", one);
        Assert.Null(ScriptOptionProfiles.GetSelection("alice", "A/Farm.cs"));
        Assert.Equal(two, ScriptOptionProfiles.GetSelection("bob", "A/Farm.cs"));
        Assert.DoesNotContain("alice", File.ReadAllText(TestEnvironment.ProfilesFile), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Four_processes_creating_profiles_lose_nothing()
    {
        string[] accounts = ["alice", "bob", "carol", "dave"];
        TestEnvironment.WriteScript("A/Farm.cs");
        await ChildProcess.RunTogetherAsync(accounts.Select(a => new[] { "create-profiles", "A/Farm.cs", a, "20" }));

        List<ScriptOptionProfiles.Profile> profiles = ScriptOptionProfiles.GetProfiles("A/Farm.cs");
        Assert.Equal(80, profiles.Select(p => p.Storage).Distinct().Count());
        foreach (string account in accounts)
            Assert.Equal($"{account} 19", profiles.Single(p => p.Storage == ScriptOptionProfiles.GetSelection(account, "A/Farm.cs")).Name);
    }

    [Fact]
    public async Task Configuring_copies_the_source_once_and_restores_the_manager()
    {
        string script = TestEnvironment.WriteScript("A/Farm.cs"), other = TestEnvironment.WriteScript("A/Other.cs");
        string one = Create(script, "One"), copy = Create(script, "Copy");
        SaveOptions(one, "from one");
        IScriptManager manager = _client.Manager;
        manager.SetLoadedScript(other);
        manager.OverrideStorage = "Queue_mine";
        string? shown = null;
        _client.OnConfigure = c => shown = $"{c.Storage}:{c.Get<string>("who")}";

        await ScriptOptionProfiles.ConfigureAsync(manager, _client.Dialogs, script, copy, one);
        Assert.Equal($"{copy}:from one", shown);
        Assert.Equal("Queue_mine", manager.OverrideStorage);
        Assert.Equal(other, manager.LoadedScript);

        SaveOptions(copy, "edited");
        await ScriptOptionProfiles.ConfigureAsync(manager, _client.Dialogs, script, copy, one);
        Assert.Equal($"{copy}:edited", shown);
    }

    [Theory]
    [InlineData("compile")]
    [InlineData("dialog")]
    [InlineData("copy")]
    [InlineData("missing")]
    public async Task Configuring_restores_the_manager_when_it_fails(string failure)
    {
        string script = TestEnvironment.WriteScript("A/Failing.cs", failure == "compile" ? "this is not C#" : null);
        string other = TestEnvironment.WriteScript("A/Other.cs");
        string one = Create(script, "One"), copy = Create(script, "Copy");
        SaveOptions(one, "one");
        IScriptManager manager = _client.Manager;
        manager.SetLoadedScript(other);
        manager.OverrideStorage = "Queue_mine";
        if (failure == "dialog")
            _client.OnConfigure = _ => throw new InvalidOperationException("no window");
        if (failure == "missing")
            File.Delete(script);

        using (failure == "copy" ? new FileStream(ScriptOptionProfiles.OptionsFile(one), FileMode.Open, FileAccess.Read, FileShare.None) : null)
            await ScriptOptionProfiles.ConfigureAsync(manager, _client.Dialogs, script, copy, one);

        Assert.NotEmpty(_client.Messages);
        Assert.Equal("Queue_mine", manager.OverrideStorage);
        Assert.Equal(other, manager.LoadedScript);
    }

    [Fact]
    public Task Pickers_follow_renames_and_deletes_and_fall_back_to_Default() => UiThread.Run(() =>
    {
        string script = TestEnvironment.WriteScript("A/Farm.cs");
        string one = Create(script, "One");
        ScriptOptionProfilePickerViewModel manager = new(null, one), squad = new("Squad options", one);
        manager.SetScript(script, keepValue: true);
        squad.SetScript(script, keepValue: true);
        Assert.Equal("One", squad.SelectedChoice!.Name);

        ScriptOptionProfiles.Rename("A/Farm.cs", one, "Renamed");
        Assert.Equal("Renamed", manager.SelectedChoice!.Name);
        Assert.Equal("Renamed", squad.SelectedChoice!.Name);

        int saved = 0;
        manager.ValueChanged += () => saved++;
        ScriptOptionProfiles.Delete("A/Farm.cs", one);
        Assert.Equal("default", manager.Value);
        // Default, not the squad's own options
        Assert.Equal("default", squad.Value);
        Assert.Equal(1, saved);

        // Another script: its own list, nothing carried over
        squad.SetScript(TestEnvironment.WriteScript("A/Other.cs"));
        Assert.Null(squad.Value);
        Assert.Equal(["Squad options", "Default"], squad.Choices.Select(c => c.Name));
    });

    [Fact]
    public void Legacy_playlists_keep_their_own_options()
    {
        string script = TestEnvironment.WriteScript("A/Farm.cs");
        Guid id = Guid.NewGuid();
        string one = Create(script, "One");
        string playlist = Path.Combine(ClientFileSources.SkuaDIR, "playlist.json");
        File.WriteAllText(playlist, JsonSerializer.Serialize(new object[]
        {
            new { Path = script, Id = id, Name = "legacy" },
            new { Path = script, Id = id, Name = "default", OptionsProfile = "default" },
            new { Path = script, Id = id, Name = "named", OptionsProfile = one },
            new { Path = script, Id = id, Name = "deleted", OptionsProfile = "Profile_Farm_00000000" },
            new { Path = script, Id = id, Name = "empty", OptionsProfile = "" }
        }));
        ScriptSchedulerViewModel scheduler = new(_client.Manager, Stub.Of<IFileDialogService>(), Stub.Of<IDiscordWebhookService>(), Stub.Of<ISettingsService>(), Stub.Of<IWindowService>(), _client.Dialogs);

        Assert.True(scheduler.LoadPlaylistFromFile(playlist));
        Assert.Equal([$"Queue_Farm_{id}", null, one, null, $"Queue_Farm_{id}"], scheduler.ScriptQueue.Select(i => i.Storage));
    }

    [Fact]
    public void Legacy_army_presets_keep_their_own_options()
    {
        string script = TestEnvironment.WriteScript("A/Farm.cs").Replace(@"\", @"\\");
        ArmyQueueConfig config = JsonSerializer.Deserialize<ArmyQueueConfig>($$"""
            {"Name":"Q","Steps":[{"Name":"Squad 1","StepScriptPath":"{{script}}","Accounts":[{"Username":"alice","DisplayName":"Alice","ScriptPath":"{{script}}"}]}]}
            """)!;
        ArmyQueueStep step = Assert.Single(config.Steps);
        Assert.Null(step.OptionsProfile);

        ArmyQueueStepViewModel stepVm = new() { Name = step.Name, StepScriptPath = step.StepScriptPath, OptionsProfileValue = step.OptionsProfile };
        ArmyQueueMemberViewModel member = new("alice", "Alice", step.Accounts[0].ScriptPath, step.Accounts[0].OptionsProfile);
        Assert.Null(stepVm.OptionsProfileValue);
        Assert.Null(member.OptionsProfileValue);
        Assert.Equal("ArmyQueue_Squad_1_Farm", ArmyQueueViewModel.GetStepStorageName(stepVm));
        Assert.Equal("ArmyQueue_Squad_1_alice_Farm", ArmyQueueViewModel.GetMemberStorageName(stepVm, member));
    }
}
