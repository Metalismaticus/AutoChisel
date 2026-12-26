using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AutomaticChiselling;

internal sealed class VoxMcpHttpRequest
{
    public string Method;
    public string Target;
    public Dictionary<string, string> Headers;
    public byte[] Body;

    public string Header(string name)
    {
        return Headers.TryGetValue(name, out var value) ? value : null;
    }
}

internal sealed class VoxMcpHttpException : Exception
{
    public readonly int Status;
    public readonly string ExtraHeader;

    public VoxMcpHttpException(int status, string message, string extraHeader = null) : base(message)
    {
        Status = status;
        ExtraHeader = extraHeader;
    }
}

internal static class VoxMcpHttpLimits
{
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxBodyBytes = 64 * 1024;
    public const int MaxHeaderCount = 64;
}

internal static class VoxMcpHttp
{
    public static async Task<VoxMcpHttpRequest> ReadAsync(NetworkStream stream, CancellationToken ct, Action<VoxMcpHttpRequest> validateHead = null)
    {
        var accumulated = new MemoryStream();
        var chunk = new byte[4096];
        int headEnd = -1;

        while (headEnd < 0)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
            if (read <= 0) throw new IOException("Connection closed before request headers.");

            int previousLength = (int)accumulated.Length;
            accumulated.Write(chunk, 0, read);
            byte[] data = accumulated.GetBuffer();
            int length = (int)accumulated.Length;
            int searchFrom = Math.Max(0, previousLength - 3);
            for (int i = searchFrom; i + 3 < length; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                {
                    headEnd = i + 4;
                    break;
                }
            }

            if (headEnd < 0 && length > VoxMcpHttpLimits.MaxHeaderBytes)
                throw new VoxMcpHttpException(431, "Request headers too large.");
        }

        if (headEnd > VoxMcpHttpLimits.MaxHeaderBytes)
            throw new VoxMcpHttpException(431, "Request headers too large.");

        byte[] all = accumulated.GetBuffer();
        int total = (int)accumulated.Length;
        string headText = Encoding.Latin1.GetString(all, 0, headEnd - 4);
        string[] lines = headText.Split(new[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length == 0) throw new VoxMcpHttpException(400, "Malformed request.");

        string requestLine = lines[0];
        for (int i = 0; i < requestLine.Length; i++)
        {
            char c = requestLine[i];
            if (c < 0x20 || c > 0x7E) throw new VoxMcpHttpException(400, "Malformed request line.");
        }

        string[] parts = requestLine.Split(' ');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0)
            throw new VoxMcpHttpException(400, "Malformed request line.");
        if (!string.Equals(parts[2], "HTTP/1.1", StringComparison.Ordinal))
            throw new VoxMcpHttpException(505, "HTTP/1.1 required.");

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        int headerCount = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0 || line[0] == ' ' || line[0] == '\t')
                throw new VoxMcpHttpException(400, "Malformed header.");
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new VoxMcpHttpException(400, "Malformed header.");

            string name = line.Substring(0, colon);
            for (int c = 0; c < name.Length; c++)
            {
                if (!IsTokenChar(name[c])) throw new VoxMcpHttpException(400, "Malformed header name.");
            }

            string value = line.Substring(colon + 1).Trim(' ', '\t');
            for (int c = 0; c < value.Length; c++)
            {
                char vc = value[c];
                if ((vc < 0x20 && vc != '\t') || vc > 0x7E)
                    throw new VoxMcpHttpException(400, "Malformed header value.");
            }

            headerCount++;
            if (headerCount > VoxMcpHttpLimits.MaxHeaderCount)
                throw new VoxMcpHttpException(431, "Too many headers.");

            string lower = name.ToLowerInvariant();
            if (headers.TryGetValue(lower, out var existing))
            {
                if (IsSensitiveHeader(lower))
                    throw new VoxMcpHttpException(400, "Duplicate header.");
                headers[lower] = existing + ", " + value;
            }
            else
            {
                headers[lower] = value;
            }
        }

        string method = parts[0];
        var request = new VoxMcpHttpRequest
        {
            Method = method,
            Target = parts[1],
            Headers = headers
        };
        validateHead?.Invoke(request);

        if (headers.ContainsKey("transfer-encoding"))
            throw new VoxMcpHttpException(400, "Transfer-Encoding is not supported.");
        if (headers.ContainsKey("expect"))
            throw new VoxMcpHttpException(417, "Expect header is not supported.");

        byte[] body = Array.Empty<byte>();
        if (string.Equals(method, "POST", StringComparison.Ordinal))
        {
            if (!headers.TryGetValue("content-length", out string lengthText) || lengthText.Length == 0)
                throw new VoxMcpHttpException(411, "Content-Length required.");

            long contentLength = 0;
            for (int c = 0; c < lengthText.Length; c++)
            {
                char lc = lengthText[c];
                if (lc < '0' || lc > '9' || contentLength > VoxMcpHttpLimits.MaxBodyBytes)
                    throw new VoxMcpHttpException(lc < '0' || lc > '9' ? 400 : 413, "Invalid or oversized Content-Length.");
                contentLength = contentLength * 10 + (lc - '0');
            }
            if (contentLength > VoxMcpHttpLimits.MaxBodyBytes)
                throw new VoxMcpHttpException(413, "Request body too large.");

            body = new byte[(int)contentLength];
            int already = total - headEnd;
            if (already > body.Length) throw new VoxMcpHttpException(400, "Unexpected request body bytes.");
            if (already > 0) Buffer.BlockCopy(all, headEnd, body, 0, already);

            int received = already;
            while (received < body.Length)
            {
                int read = await stream.ReadAsync(body.AsMemory(received, body.Length - received), ct).ConfigureAwait(false);
                if (read <= 0) throw new IOException("Connection closed before request body.");
                received += read;
            }
        }

        request.Body = body;
        return request;
    }

    static bool IsTokenChar(char c)
    {
        if (c >= 'a' && c <= 'z') return true;
        if (c >= 'A' && c <= 'Z') return true;
        if (c >= '0' && c <= '9') return true;
        return "!#$%&'*+-.^_`|~".IndexOf(c) >= 0;
    }

    static bool IsSensitiveHeader(string lowerName)
    {
        return lowerName == "authorization"
            || lowerName == "host"
            || lowerName == "origin"
            || lowerName == "content-length"
            || lowerName == "content-type"
            || lowerName == "mcp-protocol-version"
            || lowerName == "mcp-method"
            || lowerName == "mcp-name";
    }
}
