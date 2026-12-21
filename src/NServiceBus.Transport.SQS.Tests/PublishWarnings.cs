#nullable enable

namespace NServiceBus.Transport.SQS.Tests;

using System;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

static partial class PublishWarnings
{
    public static void AssertNoWarnings(string output) =>
        Assert.That(FindWarnings(output).Where(line => !IsKnownCoreWarning(line)), Is.Empty, "The publish emitted IL warnings.");

    public static string[] FindWarnings(string output) => Find(output, WarningCode());

    public static void AssertNoTransportWarnings(string output) =>
        Assert.That(FindTransportWarnings(output), Is.Empty, "NServiceBus.Transport.SQS emitted trim or Native AOT warnings.");

    public static string[] FindTransportWarnings(string output) => Find(output, TransportWarning());

    public static string[] FindConsumerWarnings(string output, string projectDirectory, params string[] warningCodes)
    {
        var comparison = projectDirectory.Contains('\\')
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var directory = NormalizePath(projectDirectory).TrimEnd('/') + "/";
        return [.. Lines(output).Where(line =>
        {
            var file = WarningFilePath().Match(line);
            var warning = WarningCode().Match(line);
            return file.Success && warning.Success && warningCodes.Contains(warning.Groups["code"].Value, StringComparer.OrdinalIgnoreCase)
                && NormalizePath(file.Groups["path"].Value).StartsWith(directory, comparison);
        }).Distinct()];
    }

    // Remove with the Core alpha that contains https://github.com/Particular/NServiceBus/pull/8115.
    static bool IsKnownCoreWarning(string line) =>
        CoreWarning().IsMatch(line) && !TransportWarning().IsMatch(line) && WarningCode().Match(line).Groups["code"].Value.Equals("IL2057", StringComparison.OrdinalIgnoreCase);

    static string[] Find(string output, Regex warning) => [.. Lines(output).Where(line => warning.IsMatch(line)).Distinct()];

    static string[] Lines(string output) => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    // On macOS the compiler can resolve the /var symlink in a temporary project path.
    static string NormalizePath(string path) =>
        path.StartsWith("/private/var/", StringComparison.Ordinal) ? path["/private".Length..] : path.Replace('\\', '/');

    [GeneratedRegex(@"warning (?<code>IL\d{4}):", RegexOptions.IgnoreCase)]
    private static partial Regex WarningCode();

    [GeneratedRegex(@"^\s*(?<path>.+?)\(\d+(,\d+)*\): ")]
    private static partial Regex WarningFilePath();

    // ILLink can report a Core member without a source location or attribute it to a source package.
    [GeneratedRegex("""
        (?:
            (?:\bNServiceBus\.Core(?:[/\\]|\.dll\b)|fastexpressioncompiler\.internal\.src|particular\.licensing\.sources)
            .*? warning\s IL[23]\d{3}:
          | ^\s* (?:NServiceBus\.|FastExpressionCompiler\.|Particular\.Licensing\.) .*? :\s*
            (?:(?:Trim|AOT)\s analysis\s)? warning\s IL[23]\d{3}:
          | warning\s IL[23]\d{3}: \s* (?:(?:Method|Field|Type)\s+'?)?
            (?:NServiceBus\.|FastExpressionCompiler\.|Particular\.Licensing\.|Assembly\s 'NServiceBus\.Core')
        )
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CoreWarning();

    // ILLink can report a transport member without a source location. Public transport types live in the NServiceBus namespace.
    [GeneratedRegex("""
        (?:
            \bNServiceBus\.Transport\.SQS(?:[/\\]|\.dll\b) .*? warning\s IL[23]\d{3}:
          | ^\s* (?:NServiceBus\.Transport\.SQS\.|NServiceBus\.(?:SqsTransport|S3Settings|S3Encryption|NullEncryption|PolicySettings|DefaultClientFactories|MessageDrivenPubSubCompatibilityModeConfiguration)\b) .*? :\s*
            (?:(?:Trim|AOT)\s analysis\s)? warning\s IL[23]\d{3}:
          | warning\s IL[23]\d{3}: \s* (?:(?:Method|Field|Type)\s+'?)?
            (?:NServiceBus\.Transport\.SQS\.|NServiceBus\.(?:SqsTransport|S3Settings|S3Encryption|NullEncryption|PolicySettings|DefaultClientFactories|MessageDrivenPubSubCompatibilityModeConfiguration)\b|Assembly\s 'NServiceBus\.Transport\.SQS')
        )
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex TransportWarning();
}
