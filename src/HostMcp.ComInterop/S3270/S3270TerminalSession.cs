using System.Diagnostics;
using System.Globalization;
using System.Text;
using HostMcp.Core.Models;
using HostMcp.Core.Terminal;

namespace HostMcp.ComInterop.S3270;

/// <summary>
/// A live 3270 terminal session backed by a headless <c>ws3270.exe</c> process communicating
/// over standard input/output using the official s3270 scripting protocol.
/// </summary>
internal sealed class S3270TerminalSession : ITerminalSession
{
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    private S3270TerminalSession(Process process, string sessionName)
    {
        _process = process;
        _stdin = process.StandardInput;
        _stdout = process.StandardOutput;
        SessionName = sessionName;
    }

    /// <inheritdoc />
    public string SessionName { get; }

    /// <inheritdoc />
    public string ProviderName => "ws3270";

    /// <inheritdoc />
    public int Rows { get; private set; } = 24;

    /// <inheritdoc />
    public int Columns { get; private set; } = 80;

    /// <inheritdoc />
    public bool IsConnected => !_disposed && !_process.HasExited;

    /// <summary>Launches <c>ws3270.exe</c> and optionally connects to a TN3270 host.</summary>
    public static async Task<S3270TerminalSession> StartAsync(
        string executablePath,
        string sessionName,
        string? hostTarget,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.ASCII,
            StandardOutputEncoding = Encoding.ASCII,
        };

        startInfo.ArgumentList.Add("-model");
        startInfo.ArgumentList.Add("3279-2-E");

        var process = Process.Start(startInfo)
            ?? throw new TerminalException($"Failed to start '{executablePath}'.");

        var session = new S3270TerminalSession(process, sessionName);
        try
        {
            if (!string.IsNullOrWhiteSpace(hostTarget))
            {
                await session.RunCommandAsync($"Connect({Escape(hostTarget)})", cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                // Verify the emulator responds immediately even without a remote host.
                await session.RunCommandAsync("Query(Model)", cancellationToken).ConfigureAwait(false);
            }

            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<ScreenModel> GetScreenAsync(CancellationToken cancellationToken = default)
    {
        var response = await RunCommandAsync("Ascii()", cancellationToken).ConfigureAwait(false);
        var (rows, cols, cursorRow, cursorCol, oia) = ParseStatusLine(response.StatusLine);
        Rows = rows;
        Columns = cols;

        var buffer = new StringBuilder(rows * cols);
        for (var r = 0; r < rows; r++)
        {
            var line = r < response.DataLines.Count ? response.DataLines[r] : string.Empty;
            if (line.Length > cols)
            {
                line = line[..cols];
            }

            buffer.Append(line.PadRight(cols));
        }

        return new ScreenModel(
            rows,
            cols,
            buffer.ToString(),
            new CursorPosition(cursorRow, cursorCol),
            [],
            oia);
    }

    /// <inheritdoc />
    public async Task<OiaStatus> GetOiaAsync(CancellationToken cancellationToken = default)
    {
        var response = await RunCommandAsync("Query(Cursor1)", cancellationToken).ConfigureAwait(false);
        var (_, _, _, _, oia) = ParseStatusLine(response.StatusLine);
        return oia;
    }

    /// <inheritdoc />
    public async Task<string> GetTextAsync(int row, int column, int length, CancellationToken cancellationToken = default)
    {
        CoordinateMapper.ToOffset(row, column, Rows, Columns);
        var cmd = string.Create(CultureInfo.InvariantCulture, $"Ascii({row - 1},{column - 1},{length})");
        var response = await RunCommandAsync(cmd, cancellationToken).ConfigureAwait(false);
        return string.Join(string.Empty, response.DataLines);
    }

    /// <inheritdoc />
    public async Task SetTextAsync(int row, int column, string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        await SetCursorAsync(row, column, cancellationToken).ConfigureAwait(false);
        await RunCommandAsync($"String(\"{Escape(text)}\")", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SendKeysAsync(IReadOnlyList<Keystroke> keystrokes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keystrokes);

        foreach (var key in keystrokes)
        {
            if (key.Kind == KeystrokeKind.Text)
            {
                await RunCommandAsync($"String(\"{Escape(key.Value)}\")", cancellationToken).ConfigureAwait(false);
                continue;
            }

            var action = MapMnemonic(key.Value);
            await RunCommandAsync(action, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<CursorPosition> GetCursorAsync(CancellationToken cancellationToken = default)
    {
        var response = await RunCommandAsync("Query(Cursor1)", cancellationToken).ConfigureAwait(false);
        var (_, _, cursorRow, cursorCol, _) = ParseStatusLine(response.StatusLine);
        return new CursorPosition(cursorRow, cursorCol);
    }

    /// <inheritdoc />
    public async Task SetCursorAsync(int row, int column, CancellationToken cancellationToken = default)
    {
        CoordinateMapper.ToOffset(row, column, Rows, Columns);
        var cmd = string.Create(CultureInfo.InvariantCulture, $"MoveCursor1({row},{column})");
        await RunCommandAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<FileTransferResult> TransferFileAsync(FileTransferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Direction == FileTransferDirection.Send && !File.Exists(request.LocalPath))
        {
            return new FileTransferResult(false, 0, $"Local file not found: '{request.LocalPath}'.");
        }

        var direction = request.Direction == FileTransferDirection.Send ? "send" : "receive";
        var args = new List<string>
        {
            $"Direction={direction}",
            $"\"LocalFile={Escape(request.LocalPath)}\"",
            $"\"HostFile={Escape(request.HostFile)}\"",
        };

        if (!string.IsNullOrWhiteSpace(request.Options))
        {
            foreach (var part in request.Options.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Equals("ASCII", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("Mode=ascii");
                }
                else if (part.Equals("BINARY", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("Mode=binary");
                }
                else if (part.Equals("CRLF", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("Cr=add");
                }
            }
        }

        try
        {
            var response = await RunCommandAsync($"Transfer({string.Join(",", args)})", cancellationToken)
                .ConfigureAwait(false);
            var bytes = File.Exists(request.LocalPath) ? new FileInfo(request.LocalPath).Length : 0;
            var message = response.DataLines.Count > 0
                ? string.Join(" ", response.DataLines)
                : $"ws3270 IND$FILE {direction} completed.";
            return new FileTransferResult(true, bytes, message);
        }
        catch (TerminalException ex)
        {
            return new FileTransferResult(false, 0, ex.Message);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                _stdin.WriteLine("Quit()");
                _stdin.Flush();
                if (!_process.WaitForExit(1500))
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception)
        {
            // Ignore shutdown errors on already terminated process.
        }
        finally
        {
            _process.Dispose();
            _gate.Dispose();
        }
    }

    private async Task<(IReadOnlyList<string> DataLines, string StatusLine)> RunCommandAsync(
        string command,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process.HasExited)
        {
            throw new TerminalException("The ws3270 process has exited.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stdin.WriteLineAsync(command.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);

            var dataLines = new List<string>();
            string? statusLine = null;

            while (true)
            {
                var line = await _stdout.ReadLineAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new TerminalException("ws3270 closed stdout unexpectedly.");

                if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    dataLines.Add(line[6..]);
                    continue;
                }

                if (line == "ok")
                {
                    return (dataLines, statusLine ?? string.Empty);
                }

                if (line == "error")
                {
                    var detail = dataLines.Count > 0 ? string.Join(" ", dataLines) : $"ws3270 rejected '{command}'.";
                    throw new TerminalException(detail);
                }

                statusLine = line;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static (int Rows, int Columns, int CursorRow, int CursorCol, OiaStatus Oia) ParseStatusLine(string statusLine)
    {
        // Standard s3270 12-field status line:
        // [0]=keyboard(U/L/E) [1]=formatting [2]=protection [3]=connection [4]=mode
        // [5]=model [6]=rows [7]=cols [8]=cursorRow(0-based) [9]=cursorCol(0-based) [10]=winId [11]=timing
        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rows = parts.Length > 6 && int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : 24;
        var cols = parts.Length > 7 && int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) && c > 0 ? c : 80;
        var cursorRow = parts.Length > 8 && int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cr) ? Math.Clamp(cr + 1, 1, rows) : 1;
        var cursorCol = parts.Length > 9 && int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cc) ? Math.Clamp(cc + 1, 1, cols) : 1;
        var keyboard = parts.Length > 0 ? parts[0] : "U";
        var inhibited = !string.Equals(keyboard, "U", StringComparison.OrdinalIgnoreCase);

        var oia = new OiaStatus(
            inhibited,
            Alarm: false,
            CommunicationError: keyboard.StartsWith("E", StringComparison.OrdinalIgnoreCase),
            StatusText: inhibited ? $"INHIBITED ({keyboard})" : "READY");

        return (rows, cols, cursorRow, cursorCol, oia);
    }

    private static string MapMnemonic(string mnemonic) => mnemonic switch
    {
        "enter" => "Enter()",
        "clear" => "Clear()",
        "tab" => "Tab()",
        "backtab" => "BackTab()",
        "home" => "Home()",
        "end" => "FieldEnd()",
        "delete" => "Delete()",
        "backspace" => "BackSpace()",
        "insert" => "Insert()",
        "eraseeof" => "EraseEOF()",
        "eraseinput" => "EraseInput()",
        "reset" => "Reset()",
        "attn" => "Attn()",
        "sysreq" => "SysReq()",
        "test" => "Test()",
        "left" => "Left()",
        "right" => "Right()",
        "up" => "Up()",
        "down" => "Down()",
        "pa1" => "PA(1)",
        "pa2" => "PA(2)",
        "pa3" => "PA(3)",
        _ when mnemonic.StartsWith("pf", StringComparison.Ordinal)
               && int.TryParse(mnemonic[2..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pf)
               && pf is >= 1 and <= 24 => string.Create(CultureInfo.InvariantCulture, $"PF({pf})"),
        _ => throw new TerminalException($"Mnemonic '[{mnemonic}]' is not supported by ws3270.")
    };

    private static string Escape(string text)
        => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
