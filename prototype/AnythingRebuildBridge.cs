using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// 工作空间级的"重建索引"：先给出计划，再执行，然后复查总数并回写指纹（07 的门禁）。
///
/// 单独一个文件而不是塞进 1300 行的文档桥：这里只有两个入口，而它要解释的东西——为什么
/// 顺序是清缓存、删、再嵌——值得单独一处写清楚，见 <see cref="EmbeddingRebuildService"/>。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>算出"要不要重建、动哪些文档"，发给页面。不动任何东西。</summary>
    private async Task SendRebuildStateAsync(string slug, string? requestId)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            Post("anything.embedding", new
            {
                ok = false,
                requestId,
                slug = string.Empty,
                state = "error",
                error = "请先选择一个知识空间。",
            });
            return;
        }

        try
        {
            var workspace = await anything.Client.GetWorkspaceAsync(slug, CancellationToken.None);
            var documents = (workspace?.Documents ?? [])
                .Select(member => member.DocPath ?? string.Empty)
                .Where(path => path.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var vectorCount = (int)Math.Max(0, workspace?.VectorCount ?? 0);

            var service = new EmbeddingRebuildService(dataRoot, anything.Client);
            var plan = service.Preview(slug, documents, vectorCount, out var profile, out var reason);
            var recorded = new EmbeddingFingerprintStore(dataRoot).Find(slug);

            Post("anything.embedding", new
            {
                ok = true,
                requestId,
                slug,
                state = "plan",
                vectorCount,
                documents = documents.Length,
                provider = profile.Provider,
                model = profile.Model,
                reason = reason?.ToString() ?? string.Empty,
                mode = plan.Mode.ToString(),
                explanation = plan.Explanation,
                estimatedBatches = plan.EstimatedBatches,
                // 没有记录不是错误：新空间就是没有记录，页面据此显示"还没有基线"。
                recorded = recorded is null ? null : new
                {
                    provider = recorded.Provider,
                    model = recorded.Model,
                    vectorCount = recorded.VectorCount,
                    updatedAt = recorded.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                },
            });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"读取重建状态失败（{exception.GetType().Name}）：{exception.Message}");
            Post("anything.embedding", new
            {
                ok = false,
                requestId,
                slug,
                state = "error",
                error = $"无法读取索引状态：{exception.Message}",
            });
        }
    }

    /// <summary>执行重建。整个过程中只有三句进度，因为上游是一次同步调用，给不出逐篇进度。</summary>
    private async Task RebuildAnythingWorkspaceAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "slug");
        var force = GetBool(message, "force");

        if (string.IsNullOrWhiteSpace(slug))
        {
            Post("anything.embedding", new
            {
                ok = false,
                requestId,
                slug = string.Empty,
                state = "error",
                error = "请先选择一个知识空间。",
            });
            return;
        }

        try
        {
            var workspace = await anything.Client.GetWorkspaceAsync(slug, CancellationToken.None);
            var documents = (workspace?.Documents ?? [])
                .Select(member => member.DocPath ?? string.Empty)
                .Where(path => path.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var vectorCount = (int)Math.Max(0, workspace?.VectorCount ?? 0);

            var service = new EmbeddingRebuildService(dataRoot, anything.Client);
            var outcome = await service.RunAsync(
                slug,
                documents,
                vectorCount,
                force,
                step => Post("anything.embedding.progress", new { requestId, slug, message = step }),
                CancellationToken.None);

            Post("anything.embedding", new
            {
                ok = outcome.Ok,
                requestId,
                slug,
                state = "done",
                vectorCount = outcome.VectorCountAfter,
                documents = outcome.Documents,
                mode = outcome.Mode.ToString(),
                reason = outcome.Reason?.ToString() ?? string.Empty,
                explanation = outcome.Message,
                before = outcome.VectorCountBefore,
                after = outcome.VectorCountAfter,
                purgedCacheFiles = outcome.PurgedCacheFiles,
                message = outcome.Message,
                error = outcome.Error,
            });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"重建索引失败（{exception.GetType().Name}）：{exception.Message}");
            Post("anything.embedding", new
            {
                ok = false,
                requestId,
                slug,
                state = "error",
                error = $"重建失败：{exception.Message}",
            });
        }
        finally
        {
            // 重建改了向量，成员列表的缓存必须失效，否则页面还显示旧数。
            lock (membershipGate)
            {
                membership = null;
            }
            await RefreshAnythingDocumentsAsync(requestId);
        }
    }
}
