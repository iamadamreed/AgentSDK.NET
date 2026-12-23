namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Writes framed UTF-8 protocol lines to a child process standard input stream.
/// </summary>
public interface ILineWriter
{
    /// <summary>
    /// Writes a single line followed by a newline delimiter.
    /// </summary>
    /// <param name="line">UTF-8 bytes excluding the trailing newline.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default);
}
