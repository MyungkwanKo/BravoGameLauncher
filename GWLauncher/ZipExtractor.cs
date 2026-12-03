using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace BravoGameLauncherGui
{
    /// <summary>
    /// ZIP 압축 해제 공용 헬퍼 — 백그라운드 스레드에서 수행(UI 멈춤 방지)하며 엔트리 단위로 취소를 확인한다.
    /// 취소 시 이미 풀린 파일은 그대로 남으므로 호출 측에서 대상 폴더를 정리해야 한다.
    /// </summary>
    public static class ZipExtractor
    {
        public static Task ExtractToDirectoryAsync(string zipPath, string destDir, CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                Directory.CreateDirectory(destDir);

                string root = Path.GetFullPath(destDir);
                if (!root.EndsWith(Path.DirectorySeparatorChar))
                    root += Path.DirectorySeparatorChar;

                using var archive = ZipFile.OpenRead(zipPath);
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string target = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    // zip-slip 방지: 대상 폴더 밖으로 나가는 엔트리 거부
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"ZIP 엔트리 경로가 대상 폴더를 벗어났습니다: {entry.FullName}");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: true);
                }
            }, cancellationToken);
        }
    }
}
