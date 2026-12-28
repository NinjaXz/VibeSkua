using System.Xml.Linq;
using Skua.Core.Interfaces;
using Skua.Core.Scripts;

namespace Skua.Tests;

// Login and relogin rules found in live runs with many accounts on one PC.
public class LoginTests
{
    // Many clients on one PC load slowly: a login cut at 15 seconds was thrown away again and again.
    [Theory]
    [InlineData(14, false, 30000, true)]
    [InlineData(16, false, 30000, false)]
    [InlineData(16, true, 30000, true)]
    [InlineData(44, true, 0, true)]
    [InlineData(46, true, 30000, false)]
    [InlineData(60, true, 90000, true)]
    [InlineData(60, false, 90000, false)]
    public void A_connected_login_gets_time_to_load(int seconds, bool connected, int loginTimeout, bool expected)
        => Assert.Equal(expected, ScriptServers.IsLoginWaitAllowed(TimeSpan.FromSeconds(seconds), connected, loginTimeout));

    // 2026-12-17: Twilly failed twice with "Connecting to game server..." and three Army accounts went to Twig.
    [Theory]
    [InlineData(1, 5, false, true)]
    [InlineData(2, 5, false, true)]
    [InlineData(3, 5, false, true)]
    [InlineData(4, 5, false, false)]
    [InlineData(1, 5, true, true)]
    [InlineData(2, 5, true, false)]
    [InlineData(3, 50, false, true)]
    [InlineData(4, 50, false, false)] // many tries: a dead server is left after four
    [InlineData(1, 2, false, true)]
    [InlineData(2, 2, false, false)]
    [InlineData(0, 1, false, true)]
    public void Relogin_fallback_keeps_the_preferred_server_through_brief_connection_failures(int failures, int tries, bool connected, bool keep)
        => Assert.Equal(keep, ScriptServers.KeepPreferredServer(failures, tries, connected));

    private static Lazy<T> Lazily<T>() where T : class => new(() => Stub.Of<T>());

    /// <summary>A game that gives every call the same answer and has nothing loaded.</summary>
    private sealed class FixedFlash(string? json) : IFlashUtil
    {
        public event FlashCallHandler? FlashCall { add { } remove { } }
        public void InitializeFlash() { }
        public string? Call(string function, params object[] args) => json;
        public T? Call<T>(string function, params object[] args) => (T?)Call(function, typeof(T), args);
        public object? Call(string function, Type type, params object[] args) => type == typeof(bool) ? function == "isNull" : json;
        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Fact]
    public void A_dropped_connection_is_not_reported_as_logged_in()
    {
        string folder = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");
        string account = Path.Combine(folder, $"{Environment.ProcessId}.txt");
        Directory.CreateDirectory(folder);
        File.WriteAllText(account, "someone");
        try
        {
            ScriptPlayer player = new(new(() => new FixedFlash("null")), Lazily<IScriptOption>(), Lazily<IScriptWait>(), Lazily<IScriptInventory>());
            Assert.False(player.LoggedIn);
        }
        finally
        {
            File.Delete(account);
        }
    }
}
