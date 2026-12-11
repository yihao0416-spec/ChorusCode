using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class AppSettingsTests
{
    [Fact]
    public void GetAppSettings_DefaultsToAskCloseAction()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"chorus-test-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(tempDir);
            var settings = db.GetAppSettings();

            Assert.Equal(CloseActions.Ask, settings.CloseAction);
            Assert.Equal(GroupModes.Mention, settings.DefaultGroupMode);
            Assert.Equal(3, settings.DefaultMaxAutoHops);
            Assert.True(settings.AccentGlow);
            Assert.True(settings.SendOnEnter);
            Assert.True(settings.ShowTrayNotifications);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void SaveAppSettings_RoundTripsAndNormalizesInvalidValues()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"chorus-test-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(tempDir);
            db.SaveAppSettings(new AppSettings
            {
                CloseAction = CloseActions.Minimize,
                DefaultWorkspace = @"E:\workspace\MyRepo",
                DefaultGroupMode = GroupModes.Broadcast,
                DefaultMaxAutoHops = 99,
                DefaultUseWorktree = true,
                AccentGlow = false,
                CompactMessages = true,
                SendOnEnter = false,
                ShowTrayNotifications = false
            });

            var loaded = db.GetAppSettings();
            Assert.Equal(CloseActions.Minimize, loaded.CloseAction);
            Assert.Equal(@"E:\workspace\MyRepo", loaded.DefaultWorkspace);
            Assert.Equal(GroupModes.Broadcast, loaded.DefaultGroupMode);
            Assert.Equal(10, loaded.DefaultMaxAutoHops);
            Assert.True(loaded.DefaultUseWorktree);
            Assert.False(loaded.AccentGlow);
            Assert.True(loaded.CompactMessages);
            Assert.False(loaded.SendOnEnter);
            Assert.False(loaded.ShowTrayNotifications);

            // Invalid closeAction normalizes safely to 'ask'
            db.SaveAppSettings(new AppSettings { CloseAction = "bogus_value", StartupView = "invalid_view" });
            var fallback = db.GetAppSettings();
            Assert.Equal(CloseActions.Ask, fallback.CloseAction);
            Assert.Equal(StartupViews.New, fallback.StartupView);

            // RecentWorkspaces MRU ordering, deduplication & 12-item cap
            var recorded = new AppSettings { StartupView = StartupViews.Last };
            for (var i = 1; i <= 15; i++)
                recorded = recorded.WithRecordedWorkspace($@"E:\repo\proj{i}");
            recorded = recorded.WithRecordedWorkspace(@"E:\repo\proj5"); // move existing to top
            db.SaveAppSettings(recorded);

            var withRecent = db.GetAppSettings();
            Assert.Equal(StartupViews.Last, withRecent.StartupView);
            Assert.Equal(12, withRecent.RecentWorkspaces.Count);
            Assert.Equal(@"E:\repo\proj5", withRecent.RecentWorkspaces[0]);
            Assert.Single(withRecent.RecentWorkspaces, p => string.Equals(p, @"E:\repo\proj5", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
