param(
    [Parameter(Mandatory = $true)][int]$PublicPort,
    [Parameter(Mandatory = $true)][string]$StateFile,
    [Parameter(Mandatory = $true)][string]$PidFile,
    [Parameter(Mandatory = $true)][int]$ParentPid
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$listener = [System.Net.HttpListener]::new()
$listener.Prefixes.Add("http://127.0.0.1:$PublicPort/")
$listener.Start()

$pidDirectory = [System.IO.Path]::GetDirectoryName($PidFile)
[System.IO.Directory]::CreateDirectory($pidDirectory) | Out-Null
[System.IO.File]::WriteAllText($PidFile, $PID.ToString([System.Globalization.CultureInfo]::InvariantCulture))

$handler = [System.Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$client = [System.Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(120)

function Test-ParentAlive {
    try {
        Get-Process -Id $ParentPid -ErrorAction Stop | Out-Null
        return $true
    }
    catch {
        return $false
    }
}

function Read-BackendPort {
    try {
        if (-not [System.IO.File]::Exists($StateFile)) {
            return 0
        }

        $text = [System.IO.File]::ReadAllText($StateFile).Trim()
        $port = 0
        if ([int]::TryParse($text, [ref]$port) -and $port -gt 0 -and $port -le 65535) {
            return $port
        }
    }
    catch {
    }

    return 0
}

function Write-ProxyResponse {
    param(
        [System.Net.HttpListenerContext]$Context,
        [int]$StatusCode,
        [byte[]]$Body,
        [string]$ContentType,
        [string]$SessionId
    )

    $Context.Response.StatusCode = $StatusCode
    $Context.Response.KeepAlive = $false
    $Context.Response.ContentType = if ([string]::IsNullOrWhiteSpace($ContentType)) { 'application/json' } else { $ContentType }
    if (-not [string]::IsNullOrWhiteSpace($SessionId)) {
        $Context.Response.Headers['mcp-session-id'] = $SessionId
    }

    $Context.Response.ContentLength64 = $Body.Length
    if ($Body.Length -gt 0) {
        $Context.Response.OutputStream.Write($Body, 0, $Body.Length)
    }

    $Context.Response.OutputStream.Close()
}

try {
    while (Test-ParentAlive) {
        $acceptTask = $listener.GetContextAsync()
        while (-not $acceptTask.Wait(500)) {
            if (-not (Test-ParentAlive)) {
                break
            }
        }

        if (-not (Test-ParentAlive)) {
            break
        }

        $context = $acceptTask.GetAwaiter().GetResult()
        $reader = [System.IO.StreamReader]::new($context.Request.InputStream, $context.Request.ContentEncoding)
        try {
            $requestBody = $reader.ReadToEnd()
        }
        finally {
            $reader.Dispose()
        }

        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        $forwarded = $false
        while (-not $forwarded -and [DateTime]::UtcNow -lt $deadline -and (Test-ParentAlive)) {
            $backendPort = Read-BackendPort
            if ($backendPort -eq 0) {
                Start-Sleep -Milliseconds 200
                continue
            }

            $message = [System.Net.Http.HttpRequestMessage]::new(
                [System.Net.Http.HttpMethod]::Post,
                "http://127.0.0.1:$backendPort/")
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($requestBody)
            $message.Content = [System.Net.Http.ByteArrayContent]::new($bytes)
            $message.Content.Headers.ContentType = [System.Net.Http.Headers.MediaTypeHeaderValue]::Parse('application/json; charset=utf-8')

            foreach ($headerName in @('Authorization', 'X-UnityMcp-AuthToken')) {
                $value = $context.Request.Headers[$headerName]
                if (-not [string]::IsNullOrWhiteSpace($value)) {
                    $message.Headers.TryAddWithoutValidation($headerName, $value) | Out-Null
                }
            }

            try {
                $backendResponse = $client.SendAsync($message).GetAwaiter().GetResult()
                try {
                    $responseBytes = $backendResponse.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                    $contentType = if ($null -eq $backendResponse.Content.Headers.ContentType) {
                        'application/json'
                    } else {
                        $backendResponse.Content.Headers.ContentType.ToString()
                    }
                    $sessionId = ''
                    if ($backendResponse.Headers.Contains('mcp-session-id')) {
                        $sessionId = ($backendResponse.Headers.GetValues('mcp-session-id') | Select-Object -First 1)
                    }

                    Write-ProxyResponse $context ([int]$backendResponse.StatusCode) $responseBytes $contentType $sessionId
                    $forwarded = $true
                }
                finally {
                    $backendResponse.Dispose()
                }
            }
            catch {
                Start-Sleep -Milliseconds 200
            }
            finally {
                $message.Dispose()
            }
        }

        if (-not $forwarded) {
            $errorBody = [System.Text.Encoding]::UTF8.GetBytes(
                '{"jsonrpc":"2.0","id":null,"error":{"code":-32003,"message":"Unity backend unavailable during domain reload."}}')
            Write-ProxyResponse $context 503 $errorBody 'application/json' ''
        }
    }
}
finally {
    $client.Dispose()
    $handler.Dispose()
    if ($listener.IsListening) {
        $listener.Stop()
    }
    try {
        [System.IO.File]::Delete($PidFile)
    }
    catch {
    }
}
