using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EmbyFeishu.Infrastructure;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Serialization;

namespace EmbyFeishu.Feishu
{
    /// <summary>
    /// 飞书 Webhook 客户端实现
    /// </summary>
    public class FeishuWebhookClient : IFeishuWebhookClient
    {
        internal static WebhookSendResult ParseResponse(string body, Func<string, FeishuWebhookResponse> deserialize)
        {
            if (string.IsNullOrWhiteSpace(body)) return WebhookSendResult.Fail("飞书响应为空，送达未确认");
            FeishuWebhookResponse response;
            try { response = deserialize(body); }
            catch (Exception) { return WebhookSendResult.Fail("无法解析飞书响应，送达未确认"); }
            if (response?.code == null) return WebhookSendResult.Fail("飞书响应缺少 code，送达未确认");
            if (response.IsSuccess) return WebhookSendResult.Ok();
            var message = response.msg ?? "";
            var cardError = message.IndexOf("invalid card", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("failed to create card content", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("parse card json", StringComparison.OrdinalIgnoreCase) >= 0
                || message.Contains("卡片格式错误");
            return WebhookSendResult.Fail("飞书业务错误 code=" + response.code, allowTextFallback: cardError);
        }

        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;

        public FeishuWebhookClient(IHttpClient httpClient, IJsonSerializer jsonSerializer, ILogger logger)
        {
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _logger = logger;
        }

        public async Task<WebhookSendResult> SendAsync(string webhookUrl, object body, int timeoutMs, CancellationToken cancellationToken)
        {
            var maskedUrl = WebhookMasker.Mask(webhookUrl);

            try
            {
                var jsonMemory = _jsonSerializer.SerializeToString(body);
                var jsonBody = jsonMemory.ToString();

                var httpRequest = new HttpRequestOptions
                {
                    Url = webhookUrl,
                    RequestContentType = "application/json",
                    RequestContent = jsonBody.AsMemory(),
                    TimeoutMs = timeoutMs,
                    CancellationToken = cancellationToken,
                    // 关闭 Emby HttpClient 自带的请求/响应/错误日志，避免完整 Webhook 地址被写入 Emby 日志
                    LogErrors = false,
                    LogRequest = false,
                    LogResponse = false,
                    BufferContent = false
                };

                using (var response = await _httpClient.Post(httpRequest).ConfigureAwait(false))
                {
                    if (response == null)
                    {
                        return WebhookSendResult.Fail("未收到响应，送达未确认");
                    }

                    using (var stream = response.Content)
                    {
                        if (stream == null)
                        {
                            return WebhookSendResult.Fail("响应内容为空，送达未确认");
                        }

                        string responseBody;
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            responseBody = await reader.ReadToEndAsync().ConfigureAwait(false);
                        }

                        return ParseResponse(responseBody, json => _jsonSerializer.DeserializeFromString<FeishuWebhookResponse>(json));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _logger.Debug("[EmbyFeishu] 请求已取消 ({0})", maskedUrl);
                return WebhookSendResult.Fail("请求已取消", false);
            }
            catch (HttpException httpEx)
            {
                // 使用 Emby 提供的结构化信息判断是否可重试，而非匹配异常文本
                var shouldRetry = httpEx.IsTimedOut || IsRetryableStatus(httpEx.StatusCode);
                var desc = httpEx.StatusCode.HasValue
                    ? string.Format("HTTP {0}", (int)httpEx.StatusCode.Value)
                    : (httpEx.IsTimedOut ? "请求超时" : "网络请求异常");
                var safe = WebhookMasker.Sanitize(httpEx.Message, webhookUrl);
                _logger.Warn("[EmbyFeishu] Webhook 请求失败: {0} ({1})", desc, maskedUrl);
                return WebhookSendResult.Fail(desc + "：" + safe, shouldRetry);
            }
            catch (Exception ex)
            {
                var isNetwork = ex is WebException || ex is IOException;
                var safe = WebhookMasker.Sanitize(ex.Message, webhookUrl);
                _logger.Warn("[EmbyFeishu] Webhook 请求失败: {0} ({1})", safe, maskedUrl);
                return WebhookSendResult.Fail(safe, isNetwork);
            }
        }

        /// <summary>
        /// 判断 HTTP 状态码是否值得重试：仅对 429 和 5xx 重试，4xx 视为配置/请求错误不重试。
        /// </summary>
        private static bool IsRetryableStatus(HttpStatusCode? code)
        {
            if (!code.HasValue)
                return true; // 状态码未知，通常是网络层问题，允许一次重试

            var c = (int)code.Value;
            if (c == 429)
                return true;
            return c >= 500 && c <= 599;
        }
    }
}
