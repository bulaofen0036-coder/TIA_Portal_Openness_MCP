using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TiaMcpServer.ModelContextProtocol
{
    /// <summary>
    /// plc-fence check API v1 over HTTP (System.Net.Http from .NET Framework, no extra package).
    /// Only created when plc-fence is enabled. The check token is sent as a Bearer header and never logged.
    /// Every failure becomes a <see cref="PlcFenceException"/>, which the guard turns into a stop.
    /// </summary>
    public sealed class PlcFenceHttpService : IPlcFenceService, IDisposable
    {
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

        private readonly HttpClient _http;
        private readonly string _baseUrl;
        private readonly string _token;

        public PlcFenceHttpService(string baseUrl, string token, HttpMessageHandler? handler = null)
        {
            _baseUrl = (baseUrl ?? "").TrimEnd('/');
            _token = token ?? "";
            _http = handler == null ? new HttpClient() : new HttpClient(handler);
            _http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;   // per call, below
        }

        /// <summary>From the TIA_MCP_PLC_FENCE_* settings. Throws PlcFenceException when they are not usable.</summary>
        public static PlcFenceHttpService FromSettings()
        {
            var url = PlcFenceSettings.Url;
            if (!PlcFenceSettings.IsLocalUrl(url))
                throw new PlcFenceException($"TIA_MCP_PLC_FENCE_URL must be a loopback address (127.0.0.1, ::1 or localhost); got '{url}'.");
            var file = PlcFenceSettings.TokenFile;
            if (file == null)
                throw new PlcFenceException("TIA_MCP_PLC_FENCE_TOKEN_FILE is not set (point it to the fence's .fence_secrets/check_token).");
            string token;
            try { token = File.ReadAllText(file).Trim(); }
            catch (Exception ex) { throw new PlcFenceException($"could not read the check token file ({ex.GetType().Name}).", ex); }
            if (token.Length == 0)
                throw new PlcFenceException("the check token file is empty.");
            return new PlcFenceHttpService(url, token);
        }

        public Task<JsonObject> CheckAsync(JsonObject request, CancellationToken cancellationToken)
            => SendAsync(HttpMethod.Post, "/check", request, CallTimeout, cancellationToken);

        public Task<JsonObject> StatusAsync(string requestId, int waitSeconds, CancellationToken cancellationToken)
            => SendAsync(HttpMethod.Get, "/check/" + Uri.EscapeDataString(requestId) + "?wait=" + waitSeconds, null,
                         TimeSpan.FromSeconds(waitSeconds) + CallTimeout, cancellationToken);

        public Task<JsonObject> UseAsync(string requestId, JsonObject request, CancellationToken cancellationToken)
            => SendAsync(HttpMethod.Post, "/check/" + Uri.EscapeDataString(requestId) + "/use", request, CallTimeout, cancellationToken);

        private async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var msg = new HttpRequestMessage(method, _baseUrl + path))
            {
                cts.CancelAfter(timeout);
                msg.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _token);
                if (body != null)
                    msg.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

                HttpResponseMessage resp;
                try
                {
                    resp = await _http.SendAsync(msg, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new PlcFenceException($"no answer within {timeout.TotalSeconds:F0} s");
                }
                catch (HttpRequestException ex)
                {
                    throw new PlcFenceException("connection failed: " + (ex.InnerException?.Message ?? ex.Message), ex);
                }

                using (resp)
                {
                    string text = resp.Content == null ? "" : await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    JsonObject? json = null;
                    try { json = JsonNode.Parse(text) as JsonObject; } catch { }
                    if ((int)resp.StatusCode != 200)
                    {
                        var why = json?["reason"] is JsonValue v && v.TryGetValue<string>(out var s) ? ": " + s : "";
                        throw new PlcFenceException($"HTTP {(int)resp.StatusCode}{why}");
                    }
                    return json ?? throw new PlcFenceException("the answer was not a JSON object");
                }
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
