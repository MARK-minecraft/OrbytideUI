using System.Security.Cryptography;
using System.Text;

namespace NativeAssistantPrototype;

/// <summary>
/// 上游的向量缓存：<c>STORAGE_DIR/vector-cache/&lt;sha1-uuid&gt;.json</c>。
///
/// 这个文件是重建索引时最容易说谎的一环。上游 <c>cachedVectorInformation</c> 只检查文件
/// 是否存在，**不看文件是否变更、也不看用的是哪个模型或哪组分块参数**；命中就直接把
/// 旧的向量灌进库里。也就是说：换了嵌入模型后如果直接调 <c>update-embeddings</c>，
/// 上游会说"成功"，而库里躺着的是上一个模型的向量。重建前必须先按文档清掉这些缓存，
/// 否则"重建完成"是一句假话。
///
/// 键的计算方式与上游一致：<c>uuidv5(文档 location, uuidv5.URL)</c>。location 是
/// <c>custom-documents/xxx.pdf-hash.json</c> 这种相对路径，不是磁盘绝对路径。
/// </summary>
public static class EmbeddingVectorCache
{
    /// <summary>uuidv5 的 URL 命名空间（RFC 4122 附录 C，与 npm uuid 的常量相同）。</summary>
    private static readonly byte[] UrlNamespace =
    [
        0x6b, 0xa7, 0xb8, 0x11, 0x9d, 0xad, 0x11, 0xd1,
        0x80, 0xb4, 0x00, 0xc0, 0x4f, 0xd4, 0x30, 0xc8,
    ];

    public static string Directory(string dataRoot)
        => Path.Combine(dataRoot, "knowledge", "anythingllm", "storage", "vector-cache");

    /// <summary>某篇文档在上游缓存里的文件名。用于删除，也用于日志。</summary>
    public static string FileNameFor(string location)
    {
        var name = Encoding.UTF8.GetBytes(location ?? string.Empty);
        var input = new byte[UrlNamespace.Length + name.Length];
        UrlNamespace.CopyTo(input, 0);
        name.CopyTo(input, UrlNamespace.Length);

        var hash = SHA1.HashData(input);
        var bytes = hash[..16];
        // version 5 + RFC 4122 variant：不这样写出来的就不是合法的 uuid，也就对不上上游的文件名。
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}.json";
    }

    /// <summary>
    /// 按文档清单清理缓存，返回实际删掉的个数。
    ///
    /// 只删清单里的文件：清空整个目录会让其他工作空间白白重嵌入一次，代价是真金白银的
    /// token 与时间。删除失败不抛异常——缓存命中只是省钱，不该让重建整个失败，但会记日志。
    /// </summary>
    public static int Purge(string dataRoot, IEnumerable<string> locations)
    {
        var directory = Directory(dataRoot);
        if (!System.IO.Directory.Exists(directory)) return 0;

        var removed = 0;
        foreach (var location in locations ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(location)) continue;
            try
            {
                var file = Path.Combine(directory, FileNameFor(location));
                if (!File.Exists(file)) continue;
                File.Delete(file);
                removed++;
            }
            catch (Exception exception)
            {
                PrototypeLog.Write(
                    $"清理向量缓存失败（{exception.GetType().Name}）：{location}；" +
                    "该文档可能会复用旧向量。");
            }
        }
        return removed;
    }

    /// <summary>当前缓存文件数。诊断用：重建前后都该是 0 个命中。</summary>
    public static int Count(string dataRoot)
    {
        var directory = Directory(dataRoot);
        try
        {
            return System.IO.Directory.Exists(directory)
                ? System.IO.Directory.GetFiles(directory, "*.json").Length
                : 0;
        }
        catch
        {
            return 0;
        }
    }
}
