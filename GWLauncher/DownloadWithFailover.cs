using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace BravoGameLauncherGui
{
    /// <summary>
    /// ZIP 다운로드 (Master/Agent failover + 이어받기).
    /// - 받는 중에는 <c>{dest}.part</c> 에 기록하고 완료(크기 검증) 후에만 <c>{dest}</c> 로 이름을 바꾼다.
    ///   → 도중에 런처가 종료돼도 불완전한 파일이 정상 캐시로 취급되지 않는다.
    /// - 취소·실패 시 <c>.part</c> 를 남겨 두고, 다음 다운로드에서 HTTP Range 로 이어받는다.
    /// - 같은 파일인지 검증하기 위해 서버 ETag(없으면 Last-Modified)를 <c>{dest}.part.meta</c> 에 저장하고 If-Range 로 보낸다.
    ///   서버 파일이 바뀌었거나(호스트 간 ETag 불일치 포함) Range 를 지원하지 않으면 서버가 200(전체)으로 응답하므로 처음부터 다시 받는다.
    /// </summary>
    public static class DownloadWithFailover
    {
        private static readonly TimeSpan StalePartAge = TimeSpan.FromDays(7);

        private static bool IsFailoverStatusCode(HttpStatusCode statusCode)
        {
            int code = (int)statusCode;
            return code == 404 || code == 408 || code == 401 || code == 403 || code >= 500;
        }

        private static string PartPath(string destPath) => destPath + ".part";
        private static string MetaPath(string destPath) => destPath + ".part.meta";

        private static void SafeDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // 삭제 실패는 상위에서 재시도/에러 처리
            }
        }

        private static void DiscardPartial(string destPath)
        {
            SafeDelete(PartPath(destPath));
            SafeDelete(MetaPath(destPath));
        }

        /// <summary>오래된(7일 초과) .part 는 서버 파일이 바뀌었을 가능성이 높고 용량만 차지하므로 정리한다.</summary>
        private static void CleanupStalePartial(string destPath, Action<string> log)
        {
            try
            {
                string part = PartPath(destPath);
                if (File.Exists(part) && DateTime.UtcNow - File.GetLastWriteTimeUtc(part) > StalePartAge)
                {
                    log("[INFO] 오래된 임시 다운로드 파일 삭제(7일 초과)");
                    DiscardPartial(destPath);
                }
            }
            catch
            {
            }
        }

        /// <param name="progress">(퍼센트 0~100, 받은 바이트(이어받은 분 포함), 총 바이트). 총 크기를 모르면 totalBytes는 0.</param>
        public static async Task DownloadToFileWithFailoverAsync(
            HttpClient http,
            string primaryUrl,
            string fallbackUrl,
            string destPath,
            Action<string> log,
            Action<double, long, long>? progress = null,
            CancellationToken cancellationToken = default)
        {
            string primaryHost = DownloadHostRouter.ExtractHost(primaryUrl);
            Exception? lastException = null;

            CleanupStalePartial(destPath, log);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                string url = attempt == 0 ? primaryUrl : fallbackUrl;
                bool isFallback = attempt > 0;

                if (isFallback)
                    log($"[HOST] failover → {DownloadHostRouter.ExtractHost(url)} 로 재시도");

                try
                {
                    await DownloadSingleUrlToFileAsync(http, url, destPath, log, progress, cancellationToken);

                    log($"[HOST] primary={primaryHost}, failover={(isFallback ? "yes" : "no")}, result=success");
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 취소: .part 는 남겨 두어 다음에 이어받는다.
                    log($"[HOST] primary={primaryHost}, cancelled=yes (임시 파일 유지 → 다음 다운로드 시 이어받기)");
                    throw;
                }
                catch (Exception ex) when (attempt == 0)
                {
                    lastException = ex;
                    log($"[HOST] primary={primaryHost} 실패: {ex.Message}");
                }
                catch (Exception ex)
                {
                    lastException = ex;
                }
            }

            log($"[HOST] primary={primaryHost}, failover=yes, result=failure (임시 파일 유지 → 다음 다운로드 시 이어받기)");
            throw lastException ?? new IOException($"ZIP 다운로드 실패: {destPath}");
        }

        private static async Task DownloadSingleUrlToFileAsync(
            HttpClient http,
            string url,
            string destPath,
            Action<string> log,
            Action<double, long, long>? progress,
            CancellationToken cancellationToken)
        {
            string partPath = PartPath(destPath);
            string metaPath = MetaPath(destPath);

            // 이어받기 후보: .part 와 검증자(ETag/Last-Modified)가 모두 있어야 한다.
            long resumeFrom = 0;
            string? validator = null;
            if (File.Exists(partPath))
            {
                resumeFrom = new FileInfo(partPath).Length;
                validator = ReadValidator(metaPath);
                if (resumeFrom <= 0 || validator == null)
                {
                    DiscardPartial(destPath);
                    resumeFrom = 0;
                    validator = null;
                }
            }

            log(resumeFrom > 0
                ? $"[INFO] ZIP 이어받기 요청: {url} (이어받는 위치 {DownloadProgressFormatter.FormatCurrentOverTotal(resumeFrom, null)})"
                : $"[INFO] ZIP 다운로드 요청: {url}");

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (resumeFrom > 0)
            {
                request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
                request.Headers.IfRange = ToRangeCondition(validator!);
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            // 이미 끝까지 받은 .part(이름 변경 직전 종료 등): 416 + 총 크기 일치 → 바로 완료 처리
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                long? total416 = response.Content.Headers.ContentRange?.Length;
                if (resumeFrom > 0 && total416 == resumeFrom)
                {
                    log("[INFO] 임시 파일이 이미 전체 크기 → 이름 변경으로 완료 처리");
                    CompleteDownload(destPath);
                    progress?.Invoke(100, resumeFrom, resumeFrom);
                    return;
                }

                // 크기가 어긋남 → 처음부터 다시
                log("[WARN] 이어받기 범위 불일치(416) → 처음부터 다시 다운로드");
                DiscardPartial(destPath);
                throw new HttpRequestException($"HTTP 416 이어받기 범위 불일치 ({url})");
            }

            if (IsFailoverStatusCode(response.StatusCode))
            {
                throw new HttpRequestException(
                    $"HTTP {(int)response.StatusCode} {response.ReasonPhrase} ({url})");
            }

            response.EnsureSuccessStatusCode();

            bool resuming = response.StatusCode == HttpStatusCode.PartialContent && resumeFrom > 0;
            long offset = 0;
            long total;

            if (resuming)
            {
                var cr = response.Content.Headers.ContentRange;
                if (cr == null || cr.From != resumeFrom)
                {
                    log("[WARN] 서버 Content-Range 가 요청과 다름 → 처음부터 다시 다운로드");
                    DiscardPartial(destPath);
                    throw new HttpRequestException($"이어받기 응답 불일치 ({url})");
                }

                offset = resumeFrom;
                total = cr.Length ?? 0;
                log($"[INFO] 이어받기 진행: {DownloadProgressFormatter.FormatCurrentOverTotal(offset, total > 0 ? total : null)}");
            }
            else
            {
                if (resumeFrom > 0)
                    log("[INFO] 서버가 이어받기를 지원하지 않거나 파일이 변경됨 → 처음부터 다운로드");

                total = response.Content.Headers.ContentLength ?? 0;
                DiscardPartial(destPath);

                // 새 다운로드: 다음 이어받기를 위해 검증자 저장
                WriteValidator(metaPath, response);
            }

            if (total < 0)
                total = 0;

            progress?.Invoke(total > 0 ? (double)offset / total * 100.0 : 0, offset, total);

            await using (var httpStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fs = new FileStream(
                partPath,
                resuming ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                useAsync: true))
            {
                byte[] buffer = new byte[1024 * 1024];
                long readTotal = offset;
                int read;
                while ((read = await httpStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    readTotal += read;

                    if (total > 0)
                    {
                        double pct = (double)readTotal / total * 100.0;
                        progress?.Invoke(Math.Min(100, pct), readTotal, total);
                    }
                    else
                    {
                        progress?.Invoke(0, readTotal, 0);
                    }
                }

                await fs.FlushAsync(cancellationToken);

                // 연결이 중간에 끊겨 정상 종료처럼 보이는 경우 방지: 크기 검증
                if (total > 0 && readTotal != total)
                    throw new IOException($"다운로드가 중간에 끊겼습니다. received={readTotal}, expected={total}");
            }

            long finalSize = new FileInfo(partPath).Length;
            CompleteDownload(destPath);
            long doneTotal = total > 0 ? total : finalSize;
            progress?.Invoke(100, finalSize, doneTotal);
        }

        /// <summary>.part → 최종 파일로 이름 변경 (기존 파일이 있으면 덮어씀), 메타 삭제.</summary>
        private static void CompleteDownload(string destPath)
        {
            File.Move(PartPath(destPath), destPath, overwrite: true);
            SafeDelete(MetaPath(destPath));
        }

        // ---- 이어받기 검증자 (ETag 우선, 약한 ETag·없음이면 Last-Modified) ----

        private static void WriteValidator(string metaPath, HttpResponseMessage response)
        {
            try
            {
                string? v = null;
                var etag = response.Headers.ETag;
                if (etag != null && !etag.IsWeak)
                    v = "E:" + etag.Tag;
                else if (response.Content.Headers.LastModified is DateTimeOffset lm)
                    v = "D:" + lm.ToString("R");

                if (v != null)
                    File.WriteAllText(metaPath, v);
                else
                    SafeDelete(metaPath); // 검증자가 없으면 이어받기 불가
            }
            catch
            {
                SafeDelete(metaPath);
            }
        }

        private static string? ReadValidator(string metaPath)
        {
            try
            {
                if (!File.Exists(metaPath))
                    return null;
                string v = File.ReadAllText(metaPath).Trim();
                return v.Length > 2 && (v.StartsWith("E:") || v.StartsWith("D:")) ? v : null;
            }
            catch
            {
                return null;
            }
        }

        private static RangeConditionHeaderValue ToRangeCondition(string validator)
        {
            string body = validator.Substring(2);
            if (validator.StartsWith("E:"))
                return new RangeConditionHeaderValue(new EntityTagHeaderValue(body));

            return new RangeConditionHeaderValue(DateTimeOffset.Parse(body, System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
