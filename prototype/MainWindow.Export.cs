using System.Text;

namespace NativeAssistantPrototype;

/// <summary>
/// Leaving the app with something usable: the conversation as Markdown through the native Save
/// dialog, and the small repair that guarantees the selected provider still owns the selected
/// model before anything is sent.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Exports the current conversation through the native Windows Save dialog.</summary>
    private async Task ExportConversationAsync()
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出对话",
                Filter = "Markdown (*.md)|*.md",
                FileName = $"OrbytideUI-{DateTime.Now:yyyyMMdd-HHmm}.md",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dialog.ShowDialog() != true) return;
            await File.WriteAllTextAsync(dialog.FileName, BuildMarkdownExport(), new UTF8Encoding(false));
            Send("conversation.exported", new { path = dialog.FileName, message = "对话已导出为 Markdown" });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Exporting conversation failed: {exception}");
            Send("error", new { message = $"导出失败：{exception.Message}" });
        }
    }

    private string BuildMarkdownExport()
    {
        var builder = new StringBuilder();
        builder.Append("# ").AppendLine(string.IsNullOrWhiteSpace(activeConversationTitle)
            ? "OrbytideUI 对话" : activeConversationTitle);
        builder.AppendLine();
        builder.Append("> 导出时间：").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
               .Append(" · 模型：").Append(settings.SelectedModelId)
               .Append(" · 服务商：").AppendLine(settings.GetSelectedConnection().Name);
        builder.AppendLine("---").AppendLine();
        foreach (var turn in turns)
        {
            builder.AppendLine(turn.Role switch
            {
                "user" => "## 你",
                "assistant" => "## OrbytideUI",
                _ => "## 系统"
            });
            builder.AppendLine();
            builder.AppendLine(AgentTools.StripToolBlocks(turn.Content));
            builder.AppendLine();
        }
        return builder.ToString();
    }

    private void EnsureSelection()
    {
        var connection = settings.FindConnection(settings.SelectedConnectionId) ?? settings.Connections.FirstOrDefault();
        if (connection is null)
        {
            return;
        }

        settings.SelectedConnectionId = connection.Id;
        if (connection.Models.All(model => !string.Equals(model.Id, settings.SelectedModelId, StringComparison.OrdinalIgnoreCase)))
        {
            settings.SelectedModelId = connection.Models.FirstOrDefault()?.Id ?? string.Empty;
        }

        if (string.IsNullOrEmpty(settings.SelectedModelId))
        {
            settings.SelectedModelId = connection.Models.FirstOrDefault()?.Id ?? string.Empty;
        }
    }
}
