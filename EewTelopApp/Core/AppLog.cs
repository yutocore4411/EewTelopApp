using System.Diagnostics;
using System.Text;

namespace EewTelopApp.Core;

/// <summary>
/// 例外を握りつぶさず、exe の隣の eew_log.txt に残す簡易ログ。
/// ログ書き込み自体の失敗でアプリが止まらないようにしてある。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 1_000_000;

    public static string PathName { get; } = Path.Combine(AppContext.BaseDirectory, "eew_log.txt");

    public static void Write(string message, Exception? ex = null)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}" + (ex == null ? "" : " : " + ex);
        Debug.WriteLine(line);
        try
        {
            lock (Gate)
            {
                var fi = new FileInfo(PathName);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    string old = PathName + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(PathName, old);
                }
                File.AppendAllText(PathName, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // ログが書けない（読み取り専用フォルダ等）場合は諦める
        }
    }
}
