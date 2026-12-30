using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Strata.Core.Connectors.Fdw;

public sealed class CredentialMaskerHelper
{
    public const string DefaultMask = "***";

    private static readonly string[] SensitiveTokens =
    [
        "password",
        "passwd",
        "pwd",
        "secret",
        "token",
        "apikey",
        "accesskey",
        "privatekey",
        "authorization",
        "credential",
        "connectionstring",
        "connstr",
        "bearer",
        "signature",
        "sig"
    ];

    private static readonly Regex BearerRegex = new(
        @"(?i)(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex KeyValueRegex = new(
        @"(?i)([A-Za-z0-9_.\-]{2,40})(\s*[:=]\s*)([""']?)([^\s,;""']+)(\3)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly HashSet<string> _extraKeys;

    public CredentialMaskerHelper(IEnumerable<string>? additionalSensitiveKeys = null)
    {
        _extraKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (additionalSensitiveKeys is null)
        {
            return;
        }

        foreach (string key in additionalSensitiveKeys)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                _extraKeys.Add(NormalizeKey(key));
            }
        }
    }

    public bool IsSensitiveKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string normalized = NormalizeKey(key);
        if (_extraKeys.Contains(normalized))
        {
            return true;
        }

        foreach (string token in SensitiveTokens)
        {
            if (normalized.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public string MaskSecret(string? value, int visiblePrefix = 0, int visibleSuffix = 0)
    {
        if (visiblePrefix < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(visiblePrefix), "Visible prefix cannot be negative.");
        }

        if (visibleSuffix < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(visibleSuffix), "Visible suffix cannot be negative.");
        }

        if (string.IsNullOrEmpty(value))
        {
            return DefaultMask;
        }

        if ((visiblePrefix == 0 && visibleSuffix == 0) || value.Length <= visiblePrefix + visibleSuffix + 2)
        {
            return DefaultMask;
        }

        string prefix = visiblePrefix > 0 ? value[..visiblePrefix] : string.Empty;
        string suffix = visibleSuffix > 0 ? value[^visibleSuffix..] : string.Empty;
        return $"{prefix}{DefaultMask}{suffix}";
    }

    public IReadOnlyDictionary<string, string> MaskOptions(
        IReadOnlyDictionary<string, string> options,
        int visibleSuffix = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        Dictionary<string, string> masked = new(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, string> pair in options)
        {
            masked[pair.Key] = IsSensitiveKey(pair.Key)
                ? MaskSecret(pair.Value, visiblePrefix: 0, visibleSuffix: visibleSuffix)
                : pair.Value;
        }

        return masked;
    }

    public string MaskConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return connectionString;
        }

        StringBuilder builder = new(connectionString.Length);
        int index = 0;
        while (index < connectionString.Length)
        {
            int segmentEnd = FindSegmentEnd(connectionString, index);
            string segment = connectionString[index..segmentEnd];
            int eqIndex = segment.IndexOf('=');

            if (eqIndex > 0)
            {
                string key = segment[..eqIndex].Trim();
                string value = segment[(eqIndex + 1)..];
                if (IsSensitiveKey(key))
                {
                    builder.Append(segment[..(eqIndex + 1)]);
                    builder.Append(MaskQuotedOrPlain(value));
                }
                else
                {
                    builder.Append(segment);
                }
            }
            else
            {
                builder.Append(segment);
            }

            if (segmentEnd < connectionString.Length)
            {
                builder.Append(';');
            }

            index = segmentEnd + 1;
        }

        return builder.ToString();
    }

    public string MaskUri(string uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
        {
            return uriText;
        }

        if (!Uri.TryCreate(uriText, UriKind.Absolute, out Uri? uri))
        {
            return SanitizeLogMessage(uriText);
        }

        UriBuilder builder = new(uri);
        if (!string.IsNullOrEmpty(builder.Password))
        {
            builder.Password = DefaultMask;
        }

        if (!string.IsNullOrEmpty(uri.Query) && uri.Query.Length > 1)
        {
            string[] parts = uri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq > 0)
                {
                    string key = Uri.UnescapeDataString(parts[i][..eq]);
                    if (IsSensitiveKey(key))
                    {
                        parts[i] = $"{parts[i][..(eq + 1)]}{DefaultMask}";
                    }
                }
            }

            builder.Query = string.Join("&", parts);
        }

        return builder.Uri.ToString();
    }

    public string SanitizeLogMessage(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message;
        }

        string step1 = BearerRegex.Replace(message, "$1" + DefaultMask);
        return KeyValueRegex.Replace(step1, match =>
        {
            string key = match.Groups[1].Value;
            if (!IsSensitiveKey(key))
            {
                return match.Value;
            }

            string sep = match.Groups[2].Value;
            string quote = match.Groups[3].Value;
            string val = match.Groups[4].Value;
            if (NormalizeKey(key) == "authorization" &&
                val.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            return $"{key}{sep}{quote}{DefaultMask}{quote}";
        });
    }

    private static int FindSegmentEnd(string input, int start)
    {
        bool inDoubleQuotes = false;
        bool inSingleQuotes = false;
        for (int i = start; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"' && !inSingleQuotes)
            {
                inDoubleQuotes = !inDoubleQuotes;
            }
            else if (c == '\'' && !inDoubleQuotes)
            {
                inSingleQuotes = !inSingleQuotes;
            }
            else if (c == ';' && !inDoubleQuotes && !inSingleQuotes)
            {
                return i;
            }
        }

        return input.Length;
    }

    private static string MaskQuotedOrPlain(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            return $"{trimmed[0]}{DefaultMask}{trimmed[^1]}";
        }

        return DefaultMask;
    }

    private static string NormalizeKey(string key)
    {
        StringBuilder sb = new(key.Length);
        foreach (char c in key)
        {
            if (c is not '_' and not '-' and not ' ')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }
}
