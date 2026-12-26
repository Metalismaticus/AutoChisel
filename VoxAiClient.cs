using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AutomaticChiselling
{
    internal static class VoxAiClient
    {
        private const string OpenAiUrl = "https://api.openai.com/v1/chat/completions";
        private const string OpenRouterUrl = "https://openrouter.ai/api/v1/chat/completions";
        private const string OllamaUrl = "http://127.0.0.1:11434/v1/chat/completions";

        internal const int MaxPromptBytes = 64 * 1024;
        internal const int MaxResponseBytes = 512 * 1024;
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);

        private static readonly SocketsHttpHandler ExternalHandler = CreateHandler(useProxy: true);
        private static readonly SocketsHttpHandler LocalHandler = CreateHandler(useProxy: false);

        internal static SocketsHttpHandler SelectHandler(Uri uri) => uri.IsLoopback ? LocalHandler : ExternalHandler;

        private static SocketsHttpHandler CreateHandler(bool useProxy) => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = useProxy,
        };

        public static Task<string> GenerateAsync(
            string provider,
            string endpoint,
            string model,
            string token,
            string prompt,
            CancellationToken ct)
            => GenerateCoreAsync(provider, endpoint, model, token, prompt, ct, null, DefaultTimeout);

        internal static Task<string> GenerateAsync(
            string provider,
            string endpoint,
            string model,
            string token,
            string prompt,
            CancellationToken ct,
            HttpMessageHandler handler,
            TimeSpan timeout)
            => GenerateCoreAsync(provider, endpoint, model, token, prompt, ct, handler, timeout);

        private static async Task<string> GenerateCoreAsync(
            string provider,
            string endpoint,
            string model,
            string token,
            string prompt,
            CancellationToken ct,
            HttpMessageHandler handler,
            TimeSpan timeout)
        {
            (Uri uri, string bearer) = ResolveTarget(provider, endpoint, token);
            string modelName = ValidateModel(model);
            ValidatePrompt(prompt);
            if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(timeout));
            ct.ThrowIfCancellationRequested();

            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                model = modelName,
                messages = new[] { new { role = "user", content = prompt } },
                stream = false,
            });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            CancellationToken requestCt = timeoutCts.Token;
            using HttpClient client = new(handler ?? SelectHandler(uri), disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Content = new ByteArrayContent(body),
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (bearer != null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

                using (HttpResponseMessage response = await SendAsync(client, request, requestCt, ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException($"AI provider returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);

                    if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
                        throw new InvalidOperationException("AI provider response exceeds the size limit.");

                    byte[] payload;
                    try
                    {
                        await using (Stream stream = await response.Content.ReadAsStreamAsync(requestCt).ConfigureAwait(false))
                        {
                            using var buffer = new MemoryStream();
                            byte[] chunk = new byte[8192];
                            int read;
                            while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), requestCt).ConfigureAwait(false)) > 0)
                            {
                                if (buffer.Length + read > MaxResponseBytes)
                                    throw new InvalidOperationException("AI provider response exceeds the size limit.");
                                buffer.Write(chunk, 0, read);
                            }
                            payload = buffer.ToArray();
                        }
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (timeoutCts.IsCancellationRequested)
                            throw new TimeoutException("AI provider request timed out.");
                        throw new HttpRequestException("AI provider request failed.");
                    }

                    return ReadContent(payload);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("AI provider request timed out.");
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException { StatusCode: null })
            {
                ct.ThrowIfCancellationRequested();
                if (timeoutCts.IsCancellationRequested)
                    throw new TimeoutException("AI provider request timed out.");
                throw new HttpRequestException("AI provider request failed.");
            }
        }

        private static async Task<HttpResponseMessage> SendAsync(
            HttpClient client,
            HttpRequestMessage request,
            CancellationToken requestCt,
            CancellationToken ct)
        {
            try
            {
                return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCt).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                ct.ThrowIfCancellationRequested();
                requestCt.ThrowIfCancellationRequested();
                throw new HttpRequestException("AI provider request failed.");
            }
        }

        private static (Uri Uri, string Bearer) ResolveTarget(string provider, string endpoint, string token)
        {
            switch (provider?.Trim().ToLowerInvariant())
            {
                case "openai":
                    return (new Uri(OpenAiUrl, UriKind.Absolute), RequireToken(token));
                case "openrouter":
                    return (new Uri(OpenRouterUrl, UriKind.Absolute), RequireToken(token));
                case "ollama":
                    return (new Uri(OllamaUrl, UriKind.Absolute), null);
                case "custom":
                    return (ValidateCustomEndpoint(endpoint), NormalizeToken(token));
                default:
                    throw new ArgumentException("Unsupported AI provider.", nameof(provider));
            }
        }

        private static string ValidateModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model))
                throw new ArgumentException("A model name is required.", nameof(model));
            string value = model.Trim();
            if (value.Length > 256)
                throw new ArgumentException("The model name is too long.", nameof(model));
            return value;
        }

        private static void ValidatePrompt(string prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt))
                throw new ArgumentException("A prompt is required.", nameof(prompt));
            if (Encoding.UTF8.GetByteCount(prompt) > MaxPromptBytes)
                throw new ArgumentException("The prompt exceeds the size limit.", nameof(prompt));
        }

        private static string RequireToken(string token)
        {
            string value = NormalizeToken(token);
            if (value == null)
                throw new ArgumentException("An API token is required.", nameof(token));
            return value;
        }

        private static string NormalizeToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return null;
            string value = token.Trim();
            foreach (char c in value)
            {
                if (c < 0x21 || c > 0x7E)
                    throw new ArgumentException("The API token contains invalid characters.", nameof(token));
            }
            return value;
        }

        private static Uri ValidateCustomEndpoint(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 2048 ||
                !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out Uri uri) ||
                string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0)
                throw new ArgumentException("A valid custom endpoint URL is required.", nameof(endpoint));

            if (uri.Scheme == Uri.UriSchemeHttps)
                return uri;
            if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
                return uri;
            throw new ArgumentException("Custom endpoints must use HTTPS or loopback HTTP.", nameof(endpoint));
        }

        private static string ReadContent(byte[] payload)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(payload);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("choices", out JsonElement choices) ||
                    choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    throw InvalidResponse();

                JsonElement first = choices[0];
                if (first.ValueKind != JsonValueKind.Object ||
                    !first.TryGetProperty("message", out JsonElement message) ||
                    message.ValueKind != JsonValueKind.Object ||
                    !message.TryGetProperty("content", out JsonElement content) ||
                    content.ValueKind != JsonValueKind.String)
                    throw InvalidResponse();

                string text = content.GetString();
                if (string.IsNullOrWhiteSpace(text))
                    throw InvalidResponse();
                return text;
            }
            catch (JsonException)
            {
                throw InvalidResponse();
            }
        }

        private static InvalidOperationException InvalidResponse() => new("AI provider returned an invalid response.");
    }
}
