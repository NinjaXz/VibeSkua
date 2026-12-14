using System.Diagnostics;
using Skua.Core.Models;
using Skua.Core.Services;

namespace Skua.Tests;

public class SettingsTests
{
    private static string SettingsFile => ClientFileSources.SkuaSettingsDIR;

    public SettingsTests()
    {
        foreach (string file in Directory.GetFiles(ClientFileSources.SkuaDIR, "Skua.settings.json*"))
            File.Delete(file);
    }

    private static UnifiedSettingsService Open(AppRole role = AppRole.Manager)
    {
        UnifiedSettingsService settings = new();
        settings.Initialize(role);
        return settings;
    }

    [Fact]
    public async Task Four_processes_changing_different_settings_lose_nothing()
    {
        Open().Set("LastServer", "Artix");
        await ChildProcess.RunTogetherAsync([
            ["set-setting", "Manager", "AutoStartScriptPath", "40"],
            ["set-setting", "Client", "CurrentTheme", "40"],
            ["set-setting", "Client", "DiscordWebhookUrl", "40"],
            ["set-setting", "Manager", "ClientDownloadPath", "40"]]);

        UnifiedSettingsService settings = Open();
        Assert.Equal("40", settings.Get<string>("AutoStartScriptPath"));
        Assert.Equal("40", settings.Get<string>("CurrentTheme"));
        Assert.Equal("40", settings.Get<string>("DiscordWebhookUrl"));
        Assert.Equal("40", settings.Get<string>("ClientDownloadPath"));
        Assert.Equal("Artix", settings.Get<string>("LastServer"));
        Assert.Empty(Directory.GetFiles(ClientFileSources.SkuaDIR, "*.tmp"));
        Assert.Empty(Directory.GetFiles(ClientFileSources.SkuaDIR, "*.corrupt-*"));
    }

    [Fact]
    public async Task Three_processes_changing_the_same_dictionary_lose_nothing()
    {
        await ChildProcess.RunTogetherAsync([["add-accounts", "a", "25"], ["add-accounts", "b", "25"], ["add-accounts", "c", "25"]]);
        Assert.Equal(75, Open().Get<Dictionary<string, AccountData>>("ManagedAccounts")!.Count);
    }

    [Fact]
    public async Task An_abandoned_mutex_does_not_block_or_break_the_next_save()
    {
        Open().Set("LastServer", "Artix");
        using Mutex keepAlive = new(false, ClientFileSources.GlobalName("VibeSkua.Settings.IO"));
        using Process child = ChildProcess.Start("abandon-mutex");
        await child.WaitForExitAsync();

        await Task.Run(() => Open().Set("LastServer", "Twilly")).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Twilly", Open().Get<string>("LastServer"));
    }

    [Fact]
    public async Task A_stuck_process_makes_a_save_fail_instead_of_hanging()
    {
        UnifiedSettingsService settings = Open();
        settings.Set("LastServer", "Artix");
        using ManualResetEventSlim held = new(), release = new();
        Thread holder = new(() =>
        {
            using Mutex mutex = new(false, ClientFileSources.GlobalName("VibeSkua.Settings.IO"));
            mutex.WaitOne();
            held.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        holder.Start();
        held.Wait();
        try
        {
            await Task.Run(() =>
            {
                Assert.Throws<InvalidOperationException>(() => settings.Set("LastServer", "Twilly"));
                Assert.False(settings.TryUpdate("LastServer", "", _ => "Twilly", out _));
            }).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal("Artix", settings.Get<string>("LastServer"));
        }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    [Fact]
    public async Task Nested_saves_release_the_mutex_completely()
    {
        UnifiedSettingsService settings = Open();
        Assert.True(settings.TryUpdate("LastServer", "", _ => "Artix", out _));
        settings.Set("LastServer", "Twilly");
        settings.SetApplicationVersion();

        // Another thread can only take it when every acquisition was released.
        bool free = false;
        Thread other = new(() =>
        {
            using Mutex mutex = new(false, ClientFileSources.GlobalName("VibeSkua.Settings.IO"));
            free = mutex.WaitOne(0);
            if (free)
                mutex.ReleaseMutex();
        });
        other.Start();
        other.Join();
        Assert.True(free);
        await Task.CompletedTask;
    }

    [Fact]
    public void A_failed_save_keeps_the_old_value_in_memory_and_on_disk()
    {
        UnifiedSettingsService settings = Open();
        settings.Set("LastServer", "Artix");
        // Readable but not replaceable
        using (new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<InvalidOperationException>(() => settings.Set("LastServer", "Twilly"));

        Assert.Equal("Artix", settings.Get<string>("LastServer"));
        Assert.Equal("Artix", Open().Get<string>("LastServer"));
        Assert.Empty(Directory.GetFiles(ClientFileSources.SkuaDIR, "*.tmp"));
    }

    [Fact]
    public void A_corrupt_file_is_kept_as_a_backup()
    {
        UnifiedSettingsService settings = Open();
        settings.Set("LastServer", "Artix");
        File.WriteAllText(SettingsFile, "{ broken");

        settings.Set("AutoStartScriptPath", "x.cs");

        Assert.Equal("{ broken", File.ReadAllText(Assert.Single(Directory.GetFiles(ClientFileSources.SkuaDIR, "*.corrupt-*"))));
        Assert.Equal("Artix", Open().Get<string>("LastServer"));
    }

    [Fact]
    public void A_corrupt_file_that_cannot_be_backed_up_is_not_overwritten()
    {
        UnifiedSettingsService settings = Open();
        File.WriteAllText(SettingsFile, "{ broken");
        using (new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<InvalidOperationException>(() => settings.Set("LastServer", "Twilly"));
        Assert.Equal("{ broken", File.ReadAllText(SettingsFile));
    }

    [Fact]
    public async Task The_manager_profile_choice_survives_a_restart()
    {
        Open().Set("AutoStartScriptProfile", "Profile_Farm_12345678");
        using Process child = ChildProcess.Start("get-setting", "AutoStartScriptProfile");
        Assert.Equal("Profile_Farm_12345678", await child.StandardOutput.ReadToEndAsync());
    }
}
