using System.Diagnostics;
using Skua.Core.Models;

namespace Skua.Tests;

public class TestEnvironmentTests
{
    private static async Task<string> DataDirOfAsync(Process child)
    {
        using (child)
        {
            string dataDir = await child.StandardOutput.ReadToEndAsync();
            await child.WaitForExitAsync();
            Assert.Equal(0, child.ExitCode);
            return dataDir;
        }
    }

    [Fact]
    public void Every_data_path_is_inside_the_tests_own_folder()
    {
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), TestEnvironment.Root, StringComparison.OrdinalIgnoreCase);
        Assert.All(
            [ClientFileSources.SkuaDIR, ClientFileSources.SkuaSettingsDIR, ClientFileSources.SkuaScriptsDIR, ClientFileSources.SkuaOptionsDIR],
            TestEnvironment.RequireInsideRoot);
    }

    [Fact]
    public async Task A_data_folder_set_by_the_user_is_never_used()
    {
        string users = Path.Combine(TestEnvironment.Root, $"Users_{Guid.NewGuid():N}");
        string dataDir = await DataDirOfAsync(ChildProcess.Start(["data-dir"], (ClientFileSources.DataDirVariable, users), (TestEnvironment.ParentDataDirVariable, null)));

        Assert.NotEqual(users, dataDir, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(ClientFileSources.SkuaDIR, dataDir, StringComparer.OrdinalIgnoreCase);
        TestEnvironment.RequireInsideRoot(dataDir);
        Assert.False(Directory.Exists(users));
    }

    [Fact]
    public async Task Child_processes_share_the_data_folder_of_the_test() =>
        Assert.Equal(ClientFileSources.SkuaDIR, await DataDirOfAsync(ChildProcess.Start("data-dir")));

    [Fact]
    public void Cleanup_refuses_a_folder_outside_the_tests_own()
    {
        // The pattern matches nothing, so even a broken check deletes no file.
        string pattern = $"{Guid.NewGuid():N}.none";
        Assert.Throws<InvalidOperationException>(() => TestEnvironment.DeleteFiles(Path.GetTempPath(), pattern));
        Assert.Throws<InvalidOperationException>(() => TestEnvironment.DeleteFiles(TestEnvironment.Root, pattern));
        Assert.Throws<InvalidOperationException>(() => TestEnvironment.DeleteFiles(TestEnvironment.Root + "Other", pattern));
        Assert.Throws<InvalidOperationException>(() => TestEnvironment.DeleteFiles(Path.Combine(TestEnvironment.Root, "..", "Other"), pattern));
    }
}
