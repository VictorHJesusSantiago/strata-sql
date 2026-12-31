using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Observability.Tracing
{
    public sealed record TraceContext(
        string TraceId,
        string SpanId,
        byte TraceFlags,
        string? TraceState = null)
    {
        public bool IsSampled => (TraceFlags & 0x01) != 0;

        public string ToTraceParent()
        {
            return $"00-{TraceId}-{SpanId}-{TraceFlags:x2}";
        }
    }

    public sealed class TraceContextPropagator
    {
        public const string TraceParentHeader = "traceparent";
        public const string TraceStateHeader = "tracestate";
        public const string BaggageHeader = "baggage";
        private const int MaxTraceStateEntries = 32;
        private const int MaxBaggageEntries = 32;

        private readonly Action<byte[]> _randomBytesFiller;

        public TraceContextPropagator(Action<byte[]>? randomBytesFiller = null)
        {
            _randomBytesFiller = randomBytesFiller ?? (static bytes => RandomNumberGenerator.Fill(bytes));
        }

        public TraceContext CreateRoot(bool sampled = true, string? traceState = null)
        {
            var traceId = GenerateNonZeroHex(16);
            var spanId = GenerateNonZeroHex(8);
            var flags = sampled ? (byte)0x01 : (byte)0x00;
            return new TraceContext(traceId, spanId, flags, NormalizeTraceState(traceState));
        }

        public TraceContext CreateChild(TraceContext parent)
        {
            ArgumentNullException.ThrowIfNull(parent);
            ValidateTraceContext(parent);
            var childSpanId = GenerateNonZeroHex(8);
            return new TraceContext(parent.TraceId, childSpanId, parent.TraceFlags, parent.TraceState);
        }

        public bool TryParseTraceParent(string? headerValue, out TraceContext? context)
        {
            context = null;
            if (string.IsNullOrWhiteSpace(headerValue))
            {
                return false;
            }

            var trimmed = headerValue.Trim();
            var parts = trimmed.Split('-');
            if (parts.Length != 4)
            {
                return false;
            }

            var version = parts[0];
            var traceId = parts[1];
            var spanId = parts[2];
            var flagsText = parts[3];

            if (version.Length != 2 || !IsLowerHex(version) || version == "ff")
            {
                return false;
            }

            if (traceId.Length != 32 || !IsLowerHex(traceId) || IsAllZeros(traceId))
            {
                return false;
            }

            if (spanId.Length != 16 || !IsLowerHex(spanId) || IsAllZeros(spanId))
            {
                return false;
            }

            if (flagsText.Length != 2 || !IsLowerHex(flagsText))
            {
                return false;
            }

            var flags = Convert.ToByte(flagsText, 16);
            context = new TraceContext(traceId, spanId, flags);
            return true;
        }

        public TraceContext ParseTraceParent(string headerValue)
        {
            if (!TryParseTraceParent(headerValue, out var context) || context is null)
            {
                throw new FormatException($"Invalid W3C traceparent header value: '{headerValue}'.");
            }

            return context;
        }

        public void Inject(TraceContext context, IDictionary<string, string> headers)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(headers);
            ValidateTraceContext(context);

            headers[TraceParentHeader] = context.ToTraceParent();
            if (!string.IsNullOrWhiteSpace(context.TraceState))
            {
                headers[TraceStateHeader] = NormalizeTraceState(context.TraceState)!;
            }
            else
            {
                headers.Remove(TraceStateHeader);
            }
        }

        public TraceContext? Extract(IReadOnlyDictionary<string, string> headers)
        {
            ArgumentNullException.ThrowIfNull(headers);

            string? traceParent = FindHeaderValue(headers, TraceParentHeader);
            if (!TryParseTraceParent(traceParent, out var context) || context is null)
            {
                return null;
            }

            string? traceState = FindHeaderValue(headers, TraceStateHeader);
            if (!string.IsNullOrWhiteSpace(traceState))
            {
                context = context with { TraceState = NormalizeTraceState(traceState) };
            }

            return context;
        }

        public IReadOnlyDictionary<string, string> ParseTraceState(string? headerValue)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(headerValue))
            {
                return result;
            }

            var entries = headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var entry in entries)
            {
                if (result.Count >= MaxTraceStateEntries)
                {
                    break;
                }

                var eqIndex = entry.IndexOf('=');
                if (eqIndex <= 0 || eqIndex == entry.Length - 1)
                {
                    continue;
                }

                var key = entry.Substring(0, eqIndex).Trim();
                var value = entry.Substring(eqIndex + 1).Trim();
                if (!IsValidKey(key) || value.Length == 0 || value.Contains('=', StringComparison.Ordinal))
                {
                    continue;
                }

                if (!result.ContainsKey(key))
                {
                    result[key] = value;
                }
            }

            return result;
        }

        public string FormatTraceState(IReadOnlyDictionary<string, string> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            var builder = new StringBuilder();
            var count = 0;

            foreach (var pair in entries)
            {
                if (count >= MaxTraceStateEntries)
                {
                    break;
                }

                if (!IsValidKey(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                {
                    throw new ArgumentException($"Invalid tracestate entry '{pair.Key}={pair.Value}'.", nameof(entries));
                }

                if (builder.Length > 0)
                {
                    builder.Append(',');
                }

                builder.Append(pair.Key).Append('=').Append(pair.Value.Trim());
                count++;
            }

            return builder.ToString();
        }

        public void InjectBaggage(IReadOnlyDictionary<string, string> baggage, IDictionary<string, string> headers)
        {
            ArgumentNullException.ThrowIfNull(baggage);
            ArgumentNullException.ThrowIfNull(headers);

            var items = baggage
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                .Take(MaxBaggageEntries)
                .Select(pair => $"{Uri.EscapeDataString(pair.Key.Trim())}={Uri.EscapeDataString(pair.Value.Trim())}");

            var formatted = string.Join(",", items);
            if (formatted.Length > 0)
            {
                headers[BaggageHeader] = formatted;
            }
            else
            {
                headers.Remove(BaggageHeader);
            }
        }

        public IReadOnlyDictionary<string, string> ExtractBaggage(IReadOnlyDictionary<string, string> headers)
        {
            ArgumentNullException.ThrowIfNull(headers);
            var raw = FindHeaderValue(headers, BaggageHeader);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return result;
            }

            var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                if (result.Count >= MaxBaggageEntries)
                {
                    break;
                }

                var eqIndex = part.IndexOf('=');
                if (eqIndex <= 0 || eqIndex == part.Length - 1)
                {
                    continue;
                }

                var key = Uri.UnescapeDataString(part.Substring(0, eqIndex).Trim());
                var value = Uri.UnescapeDataString(part.Substring(eqIndex + 1).Trim());
                if (key.Length > 0 && value.Length > 0)
                {
                    result[key] = value;
                }
            }

            return result;
        }

        private string? NormalizeTraceState(string? traceState)
        {
            if (string.IsNullOrWhiteSpace(traceState))
            {
                return null;
            }

            var parsed = ParseTraceState(traceState);
            return parsed.Count == 0 ? null : FormatTraceState(parsed);
        }

        private static string? FindHeaderValue(IReadOnlyDictionary<string, string> headers, string name)
        {
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }

            return null;
        }

        private static void ValidateTraceContext(TraceContext context)
        {
            if (context.TraceId.Length != 32 || !IsLowerHex(context.TraceId) || IsAllZeros(context.TraceId))
            {
                throw new ArgumentException($"Invalid TraceId: '{context.TraceId}'.", nameof(context));
            }

            if (context.SpanId.Length != 16 || !IsLowerHex(context.SpanId) || IsAllZeros(context.SpanId))
            {
                throw new ArgumentException($"Invalid SpanId: '{context.SpanId}'.", nameof(context));
            }
        }

        private string GenerateNonZeroHex(int byteLength)
        {
            var buffer = new byte[byteLength];
            for (var attempt = 0; attempt < 8; attempt++)
            {
                _randomBytesFiller(buffer);
                if (buffer.Any(b => b != 0))
                {
                    return Convert.ToHexStringLower(buffer);
                }
            }

            buffer[byteLength - 1] = 1;
            return Convert.ToHexStringLower(buffer);
        }

        private static bool IsLowerHex(string value)
        {
            foreach (var ch in value)
            {
                var isDigit = ch >= '0' && ch <= '9';
                var isLower = ch >= 'a' && ch <= 'f';
                if (!isDigit && !isLower)
                {
                    return false;
                }
            }

            return value.Length > 0;
        }

        private static bool IsAllZeros(string value)
        {
            foreach (var ch in value)
            {
                if (ch != '0')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsValidKey(string key)
        {
            if (key.Length == 0 || key.Length > 256)
            {
                return false;
            }

            var first = key[0];
            if (!((first >= 'a' && first <= 'z') || (first >= '0' && first <= '9')))
            {
                return false;
            }

            foreach (var ch in key)
            {
                var valid = (ch >= 'a' && ch <= 'z')
                    || (ch >= '0' && ch <= '9')
                    || ch == '_'
                    || ch == '-'
                    || ch == '*'
                    || ch == '/'
                    || ch == '@';
                if (!valid)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
