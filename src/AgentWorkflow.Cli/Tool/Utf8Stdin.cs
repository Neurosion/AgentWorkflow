using System.Text;

namespace AgentWorkflow.Cli.Tool;

// `--param @-` reads this: UTF-8 whatever the console code page, a leading UTF-8 BOM skipped, invalid bytes (a UTF-16/32 BOM included) refused rather than replaced.
public static class Utf8Stdin
{
    public static TextReader Open(Stream stdin) =>
        new StreamReader(stdin, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: false);
}
