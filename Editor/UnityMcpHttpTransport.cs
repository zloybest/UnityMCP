using System;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal sealed class UnityMcpHttpRequest
{
    public string HttpMethod { get; set; }
    public Stream InputStream { get; set; }
    public Encoding ContentEncoding { get; set; }
    public NameValueCollection Headers { get; } = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
    public IPEndPoint RemoteEndPoint { get; set; }
}

internal sealed class UnityMcpHttpResponse
{
    public int StatusCode { get; set; } = 200;
    public bool KeepAlive { get; set; }
    public string ContentType { get; set; } = "application/json";
    public Encoding ContentEncoding { get; set; } = Encoding.UTF8;
    public long ContentLength64 { get; set; }
    public NameValueCollection Headers { get; } = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
}

internal sealed class UnityMcpHttpContext : IDisposable
{
    private const int MaximumHeaderBytes = 64 * 1024;

    private readonly TcpClient client;
    private readonly NetworkStream stream;
    private bool responseWritten;

    private UnityMcpHttpContext(TcpClient client, NetworkStream stream, UnityMcpHttpRequest request)
    {
        this.client = client;
        this.stream = stream;
        Request = request;
        Response = new UnityMcpHttpResponse();
    }

    public UnityMcpHttpRequest Request { get; }
    public UnityMcpHttpResponse Response { get; }

    public static UnityMcpHttpContext Read(TcpClient client)
    {
        if (client == null)
        {
            return null;
        }

        client.ReceiveTimeout = 10000;
        client.SendTimeout = 10000;
        NetworkStream stream = client.GetStream();
        byte[] headerBytes = ReadHeaders(stream);
        string headerText = Encoding.ASCII.GetString(headerBytes);
        string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length == 0)
        {
            throw new InvalidDataException("Missing HTTP request line.");
        }

        string[] requestParts = lines[0].Split(' ');
        if (requestParts.Length < 2)
        {
            throw new InvalidDataException("Invalid HTTP request line.");
        }

        UnityMcpHttpRequest request = new UnityMcpHttpRequest
        {
            HttpMethod = requestParts[0],
            ContentEncoding = Encoding.UTF8,
            RemoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint
        };

        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            int separator = line.IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            request.Headers[line.Substring(0, separator).Trim()] = line.Substring(separator + 1).Trim();
        }

        int contentLength = 0;
        string contentLengthHeader = request.Headers["Content-Length"];
        if (!string.IsNullOrWhiteSpace(contentLengthHeader) &&
            (!int.TryParse(contentLengthHeader, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0))
        {
            throw new InvalidDataException("Invalid Content-Length header.");
        }

        byte[] body = ReadExactly(stream, contentLength);
        request.InputStream = new MemoryStream(body, writable: false);
        return new UnityMcpHttpContext(client, stream, request);
    }

    public void WriteResponse(byte[] body)
    {
        if (responseWritten)
        {
            return;
        }

        responseWritten = true;
        body = body ?? Array.Empty<byte>();
        Response.ContentLength64 = body.Length;

        StringBuilder builder = new StringBuilder();
        builder.Append("HTTP/1.1 ")
            .Append(Response.StatusCode.ToString(CultureInfo.InvariantCulture))
            .Append(' ')
            .Append(GetReasonPhrase(Response.StatusCode))
            .Append("\r\n");
        builder.Append("Content-Type: ").Append(Response.ContentType ?? "application/json").Append("\r\n");
        builder.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        builder.Append("Connection: close\r\n");

        foreach (string key in Response.Headers.AllKeys)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                builder.Append(key).Append(": ").Append(Response.Headers[key]).Append("\r\n");
            }
        }

        builder.Append("\r\n");
        byte[] headers = Encoding.ASCII.GetBytes(builder.ToString());
        stream.Write(headers, 0, headers.Length);
        if (body.Length > 0)
        {
            stream.Write(body, 0, body.Length);
        }

        stream.Flush();
    }

    public void Dispose()
    {
        Request?.InputStream?.Dispose();
        stream?.Dispose();
        client?.Close();
    }

    private static byte[] ReadHeaders(Stream stream)
    {
        using (MemoryStream buffer = new MemoryStream())
        {
            int matched = 0;
            byte[] terminator = { 13, 10, 13, 10 };
            while (buffer.Length < MaximumHeaderBytes)
            {
                int value = stream.ReadByte();
                if (value < 0)
                {
                    throw new EndOfStreamException("Connection closed before HTTP headers completed.");
                }

                byte current = (byte)value;
                buffer.WriteByte(current);
                matched = current == terminator[matched] ? matched + 1 : (current == terminator[0] ? 1 : 0);
                if (matched == terminator.Length)
                {
                    byte[] result = buffer.ToArray();
                    Array.Resize(ref result, result.Length - terminator.Length);
                    return result;
                }
            }

            throw new InvalidDataException("HTTP headers exceed the supported size.");
        }
    }

    private static byte[] ReadExactly(Stream stream, int count)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = stream.Read(buffer, offset, count - offset);
            if (read <= 0)
            {
                throw new EndOfStreamException("Connection closed before the HTTP body completed.");
            }

            offset += read;
        }

        return buffer;
    }

    private static string GetReasonPhrase(int statusCode)
    {
        switch (statusCode)
        {
            case 200: return "OK";
            case 202: return "Accepted";
            case 204: return "No Content";
            case 400: return "Bad Request";
            case 401: return "Unauthorized";
            case 403: return "Forbidden";
            case 404: return "Not Found";
            case 405: return "Method Not Allowed";
            case 409: return "Conflict";
            case 500: return "Internal Server Error";
            case 504: return "Gateway Timeout";
            default: return "Response";
        }
    }
}
