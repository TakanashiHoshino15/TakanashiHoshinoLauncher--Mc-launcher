using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace THL.Launcher.Services;

public sealed record LocalSkinInfo(string Url, string Model, int Width, int Height,
    bool LocalOnly);
public sealed record LocalSkinUpload(byte[] Png, string Model);
internal sealed record SavedSkin(string Model, int Width, int Height, long UpdatedTicks);

/// <summary>
/// 用户选择 PNG 后只保存到 THL 的本机状态目录，并给界面提供头像预览。
/// 保存本身只影响预览；MicrosoftAuthService 负责用户另行点击的正版皮肤上传。
/// 学习重点：Stream、PNG 二进制结构、长度限制、原子文件写入和异常处理。
/// </summary>
public sealed class LocalSkinService(IWebHostEnvironment environment)
{
    private const int MaxBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _directory = Path.Combine(environment.ContentRootPath, "data", "skin");
    private string ImagePath => Path.Combine(_directory, "local.png");
    private string MetadataPath => Path.Combine(_directory, "local.json");
    public string? ExistingImagePath => File.Exists(ImagePath) && File.Exists(MetadataPath)
        ? ImagePath : null;

    public LocalSkinInfo? Read()
    {
        lock (_gate)
        {
            if (!File.Exists(ImagePath) || !File.Exists(MetadataPath)) return null;
            SavedSkin saved;
            try
            {
                saved = JsonSerializer.Deserialize<SavedSkin>(File.ReadAllText(MetadataPath))
                    ?? throw new InvalidDataException("皮肤记录为空。");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("皮肤记录已损坏。", ex);
            }
            return new($"/api/skins/local/image?v={saved.UpdatedTicks}", saved.Model,
                saved.Width, saved.Height, true);
        }
    }

    /// <summary>
    /// 用户明确点击“应用到正版账号”时，才取出本机导入的 PNG。重新校验图像与记录，
    /// 避免磁盘文件被手工替换后把其他内容发送给 Minecraft 服务。
    /// 学习重点：lock 保护成对的元数据/图片读取，以及返回不可变用途的数据副本。
    /// </summary>
    public LocalSkinUpload? ReadForAccountUpload()
    {
        lock (_gate)
        {
            var info = Read();
            if (info is null) return null;
            var png = File.ReadAllBytes(ImagePath);
            if (png.Length > MaxBytes) throw new InvalidDataException("皮肤 PNG 超过 1 MB。");
            var (width, height) = CheckPng(png);
            if (width != info.Width || height != info.Height ||
                info.Model is not ("steve" or "alex"))
                throw new InvalidDataException("本地皮肤与保存的模型记录不一致，请重新导入。");
            if (height == 32 && info.Model == "alex")
                throw new InvalidDataException("64×32 旧版皮肤只支持史蒂夫模型，请重新选择。");
            return new LocalSkinUpload(png, info.Model);
        }
    }

    public async Task<LocalSkinInfo> SaveAsync(Stream source, long length, string model,
        CancellationToken ct)
    {
        if (model is not ("steve" or "alex"))
            throw new ArgumentException("请选择史蒂夫或艾利克斯模型。");
        if (length is < 67 or > MaxBytes)
            throw new ArgumentException("皮肤 PNG 大小需在 67 字节至 1 MB 之间。");
        await using var memory = new MemoryStream();
        await source.CopyToAsync(memory, ct);
        if (memory.Length != length || memory.Length > MaxBytes)
            throw new InvalidDataException("皮肤上传大小与声明不一致。");
        var png = memory.ToArray();
        var (width, height) = CheckPng(png);
        if (height == 32 && model == "alex")
            throw new ArgumentException("64×32 旧版皮肤只支持史蒂夫模型。艾利克斯皮肤需为 64×64。");
        var saved = new SavedSkin(model, width, height, DateTimeOffset.UtcNow.UtcTicks);
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            var imageTemp = ImagePath + ".tmp";
            var metadataTemp = MetadataPath + ".tmp";
            try
            {
                File.WriteAllBytes(imageTemp, png);
                File.WriteAllText(metadataTemp, JsonSerializer.Serialize(saved));
                File.Move(imageTemp, ImagePath, overwrite: true);
                File.Move(metadataTemp, MetadataPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(imageTemp)) File.Delete(imageTemp);
                if (File.Exists(metadataTemp)) File.Delete(metadataTemp);
            }
        }
        return new($"/api/skins/local/image?v={saved.UpdatedTicks}", model, width, height, true);
    }

    private static (int Width, int Height) CheckPng(byte[] png)
    {
        if (png.Length is < 67 or > MaxBytes)
            throw new InvalidDataException("皮肤 PNG 大小无效。");
        ReadOnlySpan<byte> bytes = png;
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!bytes[..8].SequenceEqual(signature)) throw new InvalidDataException("文件不是 PNG 图片。");
        var offset = 8;
        var sawHeader = false;
        var sawPixels = false;
        var sawPalette = false;
        var indexed = false;
        var width = 0;
        var height = 0;
        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < 12) throw new InvalidDataException("PNG 结构不完整。");
            var size = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            if (size > MaxBytes || (long)offset + 12 + size > bytes.Length)
                throw new InvalidDataException("PNG 数据块大小无效。");
            var type = Encoding.ASCII.GetString(bytes.Slice(offset + 4, 4));
            var chunk = bytes.Slice(offset + 4, checked((int)size + 4));
            var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(
                bytes.Slice(offset + 8 + (int)size, 4));
            if (Crc32(chunk) != expectedCrc)
                throw new InvalidDataException("PNG 数据块校验失败。");
            if (!sawHeader)
            {
                if (type != "IHDR" || size != 13)
                    throw new InvalidDataException("PNG 缺少正确的图像头。");
                var data = bytes.Slice(offset + 8, 13);
                width = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
                // PNG 的 color type 3 是索引色：像素通过 PLTE 调色板取色。
                // 很多 Minecraft 皮肤编辑器会导出此格式；浏览器和游戏都能正常解码，
                // 不能只因为它不是 RGB(2)/RGBA(6) 就拒绝一张 64×64 皮肤。
                // 学习重点：PNG 的 IHDR/PLTE/IDAT 数据块及模式匹配的组合条件。
                indexed = data[9] == 3;
                if (width != 64 || height is not (32 or 64) || data[8] != 8 ||
                    data[9] is not (2 or 3 or 6) || data[10] != 0 || data[11] != 0 || data[12] != 0)
                    throw new InvalidDataException("皮肤需为 64×64 或 64×32、8 位 RGB/RGBA/索引色 PNG。");
                sawHeader = true;
            }
            else if (type == "IHDR" || type == "acTL")
                throw new InvalidDataException("皮肤不能包含重复图像头或动画。");
            if (type == "PLTE")
            {
                // 索引色图片必须在像素数据前提供调色板；每种颜色占 3 字节 RGB。
                if (sawPalette || sawPixels || size is < 3 or > 768 || size % 3 != 0)
                    throw new InvalidDataException("PNG 调色板无效。");
                sawPalette = true;
            }
            if (type == "IDAT")
            {
                if (indexed && !sawPalette)
                    throw new InvalidDataException("索引色 PNG 缺少调色板。");
                sawPixels = true;
            }
            if (type == "IEND")
            {
                if (size != 0 || !sawPixels || offset + 12 != bytes.Length)
                    throw new InvalidDataException("PNG 图像结束位置无效。");
                return (width, height);
            }
            offset += 12 + (int)size;
        }
        throw new InvalidDataException("PNG 缺少结束数据块。");
    }

    private static uint Crc32(ReadOnlySpan<byte> input)
    {
        uint crc = 0xffffffff;
        foreach (var value in input)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}
