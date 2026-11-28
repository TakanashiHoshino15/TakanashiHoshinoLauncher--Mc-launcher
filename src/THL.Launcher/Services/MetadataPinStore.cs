using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace THL.Launcher.Services;

internal sealed record VersionMetadataPin(
    string Version, string Sha1, string Url, string AssetIndexId, string AssetIndexSha1);

/// <summary>
/// 把 THL 已验证的官方版本 JSON 身份留在私有 data 中。
/// Mojang 以后可能重发同一版本 ID 的 JSON；实例继续使用原来安装时校验过的
/// SHA1、URL 和资源索引，不会因为清单更新而覆盖共享 .minecraft 的旧文件。
/// 学习重点：record、JSON 序列化、哈希命名、临时文件后原子提交。
/// </summary>
internal sealed class MetadataPinStore
{
    private readonly string _directory;
    private readonly object _gate = new();

    public MetadataPinStore(string stateRoot) =>
        _directory = Path.Combine(stateRoot, "metadata-pins");

    public VersionMetadataPin? Read(string version)
    {
        lock (_gate)
        {
            var path = FilePath(version);
            if (!File.Exists(path)) return null;
            try
            {
                var pin = JsonSerializer.Deserialize<VersionMetadataPin>(File.ReadAllText(path))
                    ?? throw new InvalidDataException("版本元数据 pin 为空：" + path);
                Validate(pin, version);
                return pin;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("版本元数据 pin 损坏，未继续安装：" + path, ex);
            }
        }
    }

    public void Save(VersionMetadataPin pin)
    {
        Validate(pin, pin.Version);
        lock (_gate)
        {
            var path = FilePath(pin.Version);
            if (File.Exists(path))
            {
                if (Read(pin.Version) != pin)
                    throw new InvalidDataException("已有不同的版本元数据 pin，未覆盖：" + path);
                return;
            }
            Directory.CreateDirectory(_directory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(pin));
                try { File.Move(temp, path, overwrite: false); }
                catch (IOException) when (File.Exists(path) && Read(pin.Version) == pin) { }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    private string FilePath(string version)
    {
        // 游戏版本名不直接用作私有配置文件名，避免空格或 Windows 保留名造成路径问题。
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version))).ToLowerInvariant();
        return Path.Combine(_directory, name + ".json");
    }

    private static void Validate(VersionMetadataPin pin, string version)
    {
        if (pin.Version != version || string.IsNullOrWhiteSpace(pin.AssetIndexId) ||
            !ValidSha1(pin.Sha1) || !ValidSha1(pin.AssetIndexSha1) ||
            !Uri.TryCreate(pin.Url, UriKind.Absolute, out var url) ||
            url.Scheme != "https" || url.Host != "piston-meta.mojang.com")
            throw new InvalidDataException("版本元数据 pin 内容不合法。");
    }

    private static bool ValidSha1(string value) =>
        value.Length == 40 && value.All(Uri.IsHexDigit);
}
