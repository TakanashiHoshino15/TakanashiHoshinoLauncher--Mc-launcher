namespace THL.Launcher.Services;

/// <summary>
/// ResponseHeadersRead 让大文件边收边写，但 HttpClient.Timeout 通常只覆盖响应头。
/// 本工具给每次正文读取设置“无进度超时”，防止连接不断开、正文却停止时永远等待。
/// 原版、Fabric 和 Quilt 共用；学习 Stream.ReadAsync、Memory 与链接取消令牌。
/// </summary>
internal static class DownloadStream
{
    public static async Task CopyWithIdleTimeoutAsync(Stream source, Stream destination,
        CancellationToken ct)
    {
        var buffer = new byte[65536];
        var receivedData = false;
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var seconds = receivedData ? 60 : 120;
            idle.CancelAfter(TimeSpan.FromSeconds(seconds));
            int read;
            try { read = await source.ReadAsync(buffer.AsMemory(), idle.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException($"下载连续 {seconds} 秒没有收到数据，请检查网络后重试。");
            }
            if (read == 0) return;
            receivedData = true;
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }
}
