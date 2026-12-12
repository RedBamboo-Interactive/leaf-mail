using System.Text;
using Leaf.Plugins.Mail;

// Attachment text extractor. Reads one request from stdin, writes one JSON result to stdout.
// The plugin isolates this process before supplying any attachment bytes.
// Exit codes: 0 result written, 2 malformed request, 3 out of memory, 4 isolation failed.

if (OperatingSystem.IsLinux() && !LinuxProcessGuard.TryInstall()) return 4;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // legacy charsets in text parts

try
{
    var (bytes, mimeType, filename, charset) = AttachmentWire.ReadRequest(Console.OpenStandardInput());
    var result = AttachmentExtractor.Extract(bytes, mimeType, filename, charset);
    Array.Clear(bytes);
    using var stdout = Console.OpenStandardOutput();
    stdout.Write(AttachmentWire.WriteResult(result));
    return 0;
}
catch (OutOfMemoryException)
{
    return 3;
}
catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or System.Text.Json.JsonException or InvalidOperationException)
{
    return 2;
}
