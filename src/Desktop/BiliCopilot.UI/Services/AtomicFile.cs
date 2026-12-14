// Copyright (c) Bili Copilot. All rights reserved.

using System.Text;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 原子文本写入：先写同目录临时文件并刷到磁盘，再 <c>File.Move(overwrite: true)</c> 覆盖替换.
/// <para>
/// 为什么需要：用户状态文件（<c>app-state.json</c>、<c>live-emotes.json</c> 等）原来直接
/// <c>File.WriteAllText(path, …)</c>，写到一半断电 / 崩溃 / 进程被杀会留下截断的 JSON，
/// 下次启动只能整份丢弃（<see cref="AppStateStore"/> 与 <see cref="LiveEmoteStore"/> 都是 catch 后退回空状态），
/// 用户看到的就是"上次选的分区、收藏的表情都没了"。而 <c>AppStateStore</c> 还被主界面与
/// 后台通知 COM 任务两个进程同时写，没有临时文件时并发写会把内容交错.
/// </para>
/// <para>
/// 换名在同一目录内是原子操作（同卷 <c>MoveFileEx</c>），所以其它读进程看到的永远是
/// 「旧的完整文件」或「新的完整文件」，不会读到半截.
/// </para>
/// </summary>
internal static class AtomicFile
{
    /// <summary>
    /// 原子写入全部文本（UTF-8，无 BOM，与 <c>File.WriteAllText</c> 默认编码一致）.
    /// </summary>
    /// <param name="path">目标路径.</param>
    /// <param name="content">文本内容.</param>
    public static void WriteAllText(string path, string content)
    {
        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        var temp = string.Concat(path, ".", Guid.NewGuid().ToString("N"), ".tmp");
        try
        {
            using (var stream = new FileStream(
                temp,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 临时文件删不掉不影响主流程；下次覆盖时会被替换.
            }
        }
    }
}
