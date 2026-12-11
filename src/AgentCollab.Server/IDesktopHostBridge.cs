namespace AgentCollab.Server;

/// <summary>
/// Optional bridge implemented by the WPF desktop host so the embedded web UI can trigger
/// native dialogs, custom window chrome controls, tray hiding, notifications, IDE launches, and clean exit.
/// </summary>
public interface IDesktopHostBridge
{
    Task<string?> PickFolderAsync();
    Task<string?> PickFileAsync(string? filter = null);
    void MinimizeWindow();
    bool ToggleMaximizeWindow();
    string RequestCloseWindow();
    void HideToTray();
    void QuitApplication();
    void StartWindowDrag();
    bool OpenPathInExplorer(string path);
    void ShowNotification(string title, string message, string? conversationId = null);
}
