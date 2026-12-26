using System;
using System.Collections.Generic;
using Strata.Core.DataTypes.Decimal;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Math;

/// <summary>
/// Biblioteca de funções matemáticas escalares SQL (ABS, SIGN, CEIL, FLOOR, ROUND, TRUNC,
/// MOD, DIV, POWER, SQRT, CBRT, EXP, LN, LOG, FACTORIAL, GCD, LCM, WIDTH_BUCKET e CLAMP)
/// com propagação de NULL SQL e validação explícita de domínio e overflow.
/// </summary>
public static class MathScalarFunctions
{
    public const double PiValue = System.Math.PI;
    public const double EValue = System.Math.E;
    public const double TauValue = System.Math.Tau;
    private const int MaxFactorialInt64 = 20;
    private const int MaxDoubleRoundScale = 15;

    private static readonly Decimal128Arithmetic DecimalArith = new();

    public static long Abs(long value)
    {
        if (value == long.MinValue)
        {
            throw new StrataStorageException("ST4301", "Overflow aritmético ao calcular ABS(Int64.MinValue).");
        }
        return System.Math.Abs(value);
    }

    public static long? Abs(long? value) => value.HasValue ? Abs(value.Value) : null;

    public static double Abs(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        return System.Math.Abs(value);
    }

    public static double? Abs(double? value) => value.HasValue ? Abs(value.Value) : null;

    public static Decimal128 Abs(Decimal128 value) => DecimalArith.Abs(value);

    public static Decimal128? Abs(Decimal128? value) => value.HasValue ? Abs(value.Value) : null;

    public static int Sign(long value) => System.Math.Sign(value);

    public static int? Sign(long? value) => value.HasValue ? Sign(value.Value) : null;

    public static double Sign(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value > 0.0)
        {
            return 1.0;
        }
        if (value < 0.0)
        {
            return -1.0;
        }
        return 0.0;
    }

    public static double? Sign(double? value) => value.HasValue ? Sign(value.Value) : null;

    public static int Sign(Decimal128 value) => value.Sign;

    public static int? Sign(Decimal128? value) => value.HasValue ? value.Value.Sign : null;

    public static double Ceil(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return value;
        }
        return NormalizeSignedZero(System.Math.Ceiling(value));
    }

    public static double? Ceil(double? value) => value.HasValue ? Ceil(value.Value) : null;

    public static Decimal128 Ceil(Decimal128 value) => DecimalArith.Ceiling(value);

    public static double Floor(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return value;
        }
        return NormalizeSignedZero(System.Math.Floor(value));
    }

    public static double? Floor(double? value) => value.HasValue ? Floor(value.Value) : null;

    public static Decimal128 Floor(Decimal128 value) => DecimalArith.Floor(value);

    public static double Round(double value, int decimals = 0)
    {
        ValidateRoundScale(decimals);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return value;
        }
        if (decimals >= 0)
        {
            return NormalizeSignedZero(System.Math.Round(value, decimals, MidpointRounding.AwayFromZero));
        }

        double factor = Pow10Double(-decimals);
        double scaled = value / factor;
        double rounded = System.Math.Round(scaled, 0, MidpointRounding.AwayFromZero) * factor;
        if (double.IsInfinity(rounded))
        {
            throw new StrataStorageException("ST4301", "Overflow aritmético ao executar ROUND em escala negativa.");
        }
        return NormalizeSignedZero(rounded);
    }

    public static double? Round(double? value, int decimals = 0) => value.HasValue ? Round(value.Value, decimals) : null;

    public static Decimal128 Round(Decimal128 value, int decimals = 0) => DecimalArith.Round(value, decimals);

    public static double Trunc(double value, int decimals = 0)
    {
        ValidateRoundScale(decimals);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return value;
        }
        if (decimals == 0)
        {
            return NormalizeSignedZero(System.Math.Truncate(value));
        }
        if (decimals > 0)
        {
            double factor = Pow10Double(decimals);
            double scaled = value * factor;
            if (double.IsInfinity(scaled))
            {
                return value;
            }
            return NormalizeSignedZero(System.Math.Truncate(scaled) / factor);
        }

        double downFactor = Pow10Double(-decimals);
        return NormalizeSignedZero(System.Math.Truncate(value / downFactor) * downFactor);
    }

    public static double? Trunc(double? value, int decimals = 0) => value.HasValue ? Trunc(value.Value, decimals) : null;

    public static Decimal128 Trunc(Decimal128 value, int decimals = 0) => DecimalArith.Truncate(value, decimals);

    public static long Div(long dividend, long divisor)
    {
        if (divisor == 0)
        {
            throw new StrataStorageException("ST4303", "Divisão inteira por zero em DIV().");
        }
        if (dividend == long.MinValue && divisor == -1L)
        {
            throw new StrataStorageException("ST4301", "Overflow aritmético ao dividir Int64.MinValue por -1.");
        }
        return dividend / divisor;
    }

    public static long? Div(long? dividend, long? divisor)
    {
        if (!dividend.HasValue || !divisor.HasValue)
        {
            return null;
        }
        return Div(dividend.Value, divisor.Value);
    }

    public static long Mod(long dividend, long divisor)
    {
        if (divisor == 0)
        {
            throw new StrataStorageException("ST4303", "Divisão por zero na função MOD().");
        }
        if (dividend == long.MinValue && divisor == -1L)
        {
            return 0L;
        }
        return dividend % divisor;
    }

    public static long? Mod(long? dividend, long? divisor)
    {
        if (!dividend.HasValue || !divisor.HasValue)
        {
            return null;
        }
        return Mod(dividend.Value, divisor.Value);
    }

    public static double Mod(double dividend, double divisor)
    {
        if (divisor == 0.0)
        {
            throw new StrataStorageException("ST4303", "Divisão por zero na função MOD().");
        }
        if (double.IsNaN(dividend) || double.IsNaN(divisor))
        {
            return double.NaN;
        }
        return NormalizeSignedZero(dividend % divisor);
    }

    public static double? Mod(double? dividend, double? divisor)
    {
        if (!dividend.HasValue || !divisor.HasValue)
        {
            return null;
        }
        return Mod(dividend.Value, divisor.Value);
    }

    public static Decimal128 Mod(Decimal128 dividend, Decimal128 divisor) => DecimalArith.Modulo(dividend, divisor);

    public static double Power(double baseValue, double exponent)
    {
        if (double.IsNaN(baseValue) || double.IsNaN(exponent))
        {
            return double.NaN;
        }
        if (baseValue == 0.0 && exponent < 0.0)
        {
            throw new StrataStorageException("ST4303", "Potência negativa de zero resulta em divisão por zero.");
        }
        if (baseValue < 0.0 && double.IsFinite(exponent) && exponent != System.Math.Truncate(exponent))
        {
            throw new StrataStorageException("ST4304", "Base negativa com expoente não inteiro é inválida no domínio real.");
        }

        double result = System.Math.Pow(baseValue, exponent);
        if (double.IsFinite(baseValue) && double.IsFinite(exponent) && double.IsInfinity(result))
        {
            throw new StrataStorageException("ST4301", "Overflow aritmético ao calcular POWER().");
        }
        return NormalizeSignedZero(result);
    }

    public static double? Power(double? baseValue, double? exponent)
    {
        if (!baseValue.HasValue || !exponent.HasValue)
        {
            return null;
        }
        return Power(baseValue.Value, exponent.Value);
    }

    public static Decimal128 Power(Decimal128 baseValue, int exponent, byte? maxScale = null)
        => DecimalArith.Power(baseValue, exponent, maxScale);

    public static double Sqrt(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value < 0.0)
        {
            throw new StrataStorageException("ST4304", $"SQRT() não aceita argumento negativo: {value}.");
        }
        return NormalizeSignedZero(System.Math.Sqrt(value));
    }

    public static double? Sqrt(double? value) => value.HasValue ? Sqrt(value.Value) : null;

    public static double Cbrt(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        return NormalizeSignedZero(System.Math.Cbrt(value));
    }

    public static double? Cbrt(double? value) => value.HasValue ? Cbrt(value.Value) : null;

    public static double Exp(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        double result = System.Math.Exp(value);
        if (double.IsFinite(value) && double.IsInfinity(result))
        {
            throw new StrataStorageException("ST4301", $"Overflow aritmético ao calcular EXP({value}).");
        }
        return result;
    }

    public static double? Exp(double? value) => value.HasValue ? Exp(value.Value) : null;

    public static double Ln(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value <= 0.0)
        {
            throw new StrataStorageException("ST4304", $"LN() requer argumento estritamente positivo (recebido {value}).");
        }
        return NormalizeSignedZero(System.Math.Log(value));
    }

    public static double? Ln(double? value) => value.HasValue ? Ln(value.Value) : null;

    public static double Log10(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value <= 0.0)
        {
            throw new StrataStorageException("ST4304", $"LOG10() requer argumento estritamente positivo (recebido {value}).");
        }
        return NormalizeSignedZero(System.Math.Log10(value));
    }

    public static double? Log10(double? value) => value.HasValue ? Log10(value.Value) : null;

    public static double Log(double baseValue, double value)
    {
        if (double.IsNaN(baseValue) || double.IsNaN(value))
        {
            return double.NaN;
        }
        if (baseValue <= 0.0 || baseValue == 1.0)
        {
            throw new StrataStorageException("ST4304", $"Base de LOG() deve ser positiva e diferente de 1 (recebido {baseValue}).");
        }
        if (value <= 0.0)
        {
            throw new StrataStorageException("ST4304", $"Argumento de LOG() deve ser estritamente positivo (recebido {value}).");
        }
        return NormalizeSignedZero(System.Math.Log(value, baseValue));
    }

    public static double? Log(double? baseValue, double? value)
    {
        if (!baseValue.HasValue || !value.HasValue)
        {
            return null;
        }
        return Log(baseValue.Value, value.Value);
    }

    public static long Factorial(int n)
    {
        if (n < 0)
        {
            throw new StrataStorageException("ST4304", $"FACTORIAL() não definido para inteiro negativo: {n}.");
        }
        if (n > MaxFactorialInt64)
        {
            throw new StrataStorageException("ST4301", $"Overflow em FACTORIAL({n}): máximo suportado em Int64 é {MaxFactorialInt64}.");
        }

        long acc = 1L;
        for (int i = 2; i <= n; i++)
        {
            acc *= i;
        }
        return acc;
    }

    public static long Gcd(long a, long b)
    {
        ulong ua = ToUnsignedMagnitude(a);
        ulong ub = ToUnsignedMagnitude(b);
        while (ub != 0UL)
        {
            ulong temp = ua % ub;
            ua = ub;
            ub = temp;
        }
        if (ua > (ulong)long.MaxValue)
        {
            throw new StrataStorageException("ST4301", "Overflow aritmético ao calcular GCD(Int64.MinValue, 0).");
        }
        return (long)ua;
    }

    public static long Lcm(long a, long b)
    {
        if (a == 0L || b == 0L)
        {
            return 0L;
        }
        ulong ua = ToUnsignedMagnitude(a);
        ulong ub = ToUnsignedMagnitude(b);
        ulong g = (ulong)Gcd(a, b);
        Int128 product = (Int128)(ua / g) * (Int128)ub;
        if (product > long.MaxValue)
        {
            throw new StrataStorageException("ST4301", $"Overflow aritmético em LCM({a}, {b}).");
        }
        return (long)product;
    }

    public static int WidthBucket(double operand, double bound1, double bound2, int bucketCount)
    {
        if (bucketCount <= 0)
        {
            throw new StrataStorageException("ST4305", $"Número de buckets em WIDTH_BUCKET deve ser positivo (recebido {bucketCount}).");
        }
        if (!double.IsFinite(bound1) || !double.IsFinite(bound2) || bound1 == bound2)
        {
            throw new StrataStorageException("ST4305", "Limites de WIDTH_BUCKET devem ser finitos e distintos.");
        }
        if (double.IsNaN(operand))
        {
            throw new StrataStorageException("ST4305", "Operando de WIDTH_BUCKET não pode ser NaN.");
        }

        if (bound1 < bound2)
        {
            if (operand < bound1)
            {
                return 0;
            }
            if (operand >= bound2)
            {
                return bucketCount + 1;
            }
            double ratio = (operand - bound1) / (bound2 - bound1);
            int bucket = (int)System.Math.Floor(ratio * bucketCount) + 1;
            return System.Math.Clamp(bucket, 1, bucketCount);
        }

        if (operand > bound1)
        {
            return 0;
        }
        if (operand <= bound2)
        {
            return bucketCount + 1;
        }
        double descRatio = (bound1 - operand) / (bound1 - bound2);
        int descBucket = (int)System.Math.Floor(descRatio * bucketCount) + 1;
        return System.Math.Clamp(descBucket, 1, bucketCount);
    }

    public static int WidthBucketThresholds(double operand, IReadOnlyList<double> thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        if (thresholds.Count == 0)
        {
            throw new StrataStorageException("ST4305", "Lista de limiares de WIDTH_BUCKET não pode ser vazia.");
        }
        if (double.IsNaN(operand))
        {
            throw new StrataStorageException("ST4305", "Operando de WIDTH_BUCKET não pode ser NaN.");
        }

        for (int i = 0; i < thresholds.Count; i++)
        {
            if (double.IsNaN(thresholds[i]))
            {
                throw new StrataStorageException("ST4305", "Limiar NaN inválido em WIDTH_BUCKET.");
            }
            if (i > 0 && thresholds[i] < thresholds[i - 1])
            {
                throw new StrataStorageException("ST4305", "Limiares de WIDTH_BUCKET devem estar em ordem crescente.");
            }
        }

        int lo = 0;
        int hi = thresholds.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (thresholds[mid] <= operand)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    public static double Clamp(double value, double minValue, double maxValue)
    {
        if (double.IsNaN(minValue) || double.IsNaN(maxValue) || minValue > maxValue)
        {
            throw new StrataStorageException("ST4305", "Intervalo [min, max] inválido em CLAMP().");
        }
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        return System.Math.Clamp(value, minValue, maxValue);
    }

    public static int Scale(Decimal128 value) => value.Scale;

    public static int MinScale(Decimal128 value) => value.Normalize().Scale;

    public static Decimal128 TrimScale(Decimal128 value) => value.Normalize();

    public static double? Evaluate(string functionName, IReadOnlyList<double?> arguments)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new StrataStorageException("ST4306", "Nome de função matemática não pode ser vazio.");
        }
        ArgumentNullException.ThrowIfNull(arguments);

        string op = functionName.Trim().ToUpperInvariant();
        if (op == "PI")
        {
            EnsureArity(op, arguments, 0);
            return PiValue;
        }
        if (op == "E")
        {
            EnsureArity(op, arguments, 0);
            return EValue;
        }

        foreach (double? arg in arguments)
        {
            if (!arg.HasValue)
            {
                ValidateKnownSignatureForNull(op, arguments.Count);
                return null;
            }
        }

        return op switch
        {
            "ABS" => InvokeUnary(op, arguments, Abs),
            "SIGN" => InvokeUnary(op, arguments, Sign),
            "CEIL" or "CEILING" => InvokeUnary(op, arguments, Ceil),
            "FLOOR" => InvokeUnary(op, arguments, Floor),
            "SQRT" => InvokeUnary(op, arguments, Sqrt),
            "CBRT" => InvokeUnary(op, arguments, Cbrt),
            "EXP" => InvokeUnary(op, arguments, Exp),
            "LN" => InvokeUnary(op, arguments, Ln),
            "LOG10" => InvokeUnary(op, arguments, Log10),
            "ROUND" => EvaluateRoundOrTrunc(op, arguments, isRound: true),
            "TRUNC" or "TRUNCATE" => EvaluateRoundOrTrunc(op, arguments, isRound: false),
            "MOD" => InvokeBinary(op, arguments, Mod),
            "DIV" => InvokeBinary(op, arguments, (a, b) => Div(ToCheckedInt64(a, op), ToCheckedInt64(b, op))),
            "POWER" or "POW" => InvokeBinary(op, arguments, Power),
            "LOG" => arguments.Count == 1 ? Log10(arguments[0]!.Value) : InvokeBinary(op, arguments, Log),
            "FACTORIAL" => InvokeUnary(op, arguments, x => Factorial(ToCheckedInt32(x, op))),
            "GCD" => InvokeBinary(op, arguments, (a, b) => Gcd(ToCheckedInt64(a, op), ToCheckedInt64(b, op))),
            "LCM" => InvokeBinary(op, arguments, (a, b) => Lcm(ToCheckedInt64(a, op), ToCheckedInt64(b, op))),
            "CLAMP" => EvaluateClamp(op, arguments),
            "WIDTH_BUCKET" => EvaluateWidthBucket(op, arguments),
            _ => throw new StrataStorageException("ST4306", $"Função matemática escalar desconhecida: '{functionName}'.")
        };
    }

    private static double EvaluateRoundOrTrunc(string op, IReadOnlyList<double?> args, bool isRound)
    {
        if (args.Count < 1 || args.Count > 2)
        {
            throw new StrataStorageException("ST4306", $"Função {op} espera 1 ou 2 argumentos (recebido {args.Count}).");
        }
        int decimals = args.Count == 2 ? ToCheckedInt32(args[1]!.Value, op) : 0;
        return isRound ? Round(args[0]!.Value, decimals) : Trunc(args[0]!.Value, decimals);
    }

    private static double EvaluateClamp(string op, IReadOnlyList<double?> args)
    {
        EnsureArity(op, args, 3);
        return Clamp(args[0]!.Value, args[1]!.Value, args[2]!.Value);
    }

    private static double EvaluateWidthBucket(string op, IReadOnlyList<double?> args)
    {
        EnsureArity(op, args, 4);
        int count = ToCheckedInt32(args[3]!.Value, op);
        return WidthBucket(args[0]!.Value, args[1]!.Value, args[2]!.Value, count);
    }

    private static double InvokeUnary(string op, IReadOnlyList<double?> args, Func<double, double> fn)
    {
        EnsureArity(op, args, 1);
        return fn(args[0]!.Value);
    }

    private static double InvokeBinary(string op, IReadOnlyList<double?> args, Func<double, double, double> fn)
    {
        EnsureArity(op, args, 2);
        return fn(args[0]!.Value, args[1]!.Value);
    }

    private static void ValidateKnownSignatureForNull(string op, int argCount)
    {
        switch (op)
        {
            case "ABS":
            case "SIGN":
            case "CEIL":
            case "CEILING":
            case "FLOOR":
            case "SQRT":
            case "CBRT":
            case "EXP":
            case "LN":
            case "LOG10":
            case "FACTORIAL":
                if (argCount != 1)
                {
                    throw new StrataStorageException("ST4306", $"Função {op} espera 1 argumento (recebido {argCount}).");
                }
                break;
            case "ROUND":
            case "TRUNC":
            case "TRUNCATE":
            case "LOG":
                if (argCount < 1 || argCount > 2)
                {
                    throw new StrataStorageException("ST4306", $"Função {op} espera 1 ou 2 argumentos (recebido {argCount}).");
                }
                break;
            case "MOD":
            case "DIV":
            case "POWER":
            case "POW":
            case "GCD":
            case "LCM":
                if (argCount != 2)
                {
                    throw new StrataStorageException("ST4306", $"Função {op} espera 2 argumentos (recebido {argCount}).");
                }
                break;
            case "CLAMP":
                if (argCount != 3)
                {
                    throw new StrataStorageException("ST4306", $"Função {op} espera 3 argumentos (recebido {argCount}).");
                }
                break;
            case "WIDTH_BUCKET":
                if (argCount != 4)
                {
                    throw new StrataStorageException("ST4306", $"Função {op} espera 4 argumentos (recebido {argCount}).");
                }
                break;
            default:
                throw new StrataStorageException("ST4306", $"Função matemática escalar desconhecida: '{op}'.");
        }
    }

    private static void EnsureArity(string op, IReadOnlyList<double?> args, int expected)
    {
        if (args.Count != expected)
        {
            throw new StrataStorageException("ST4306", $"Função {op} espera {expected} argumento(s) (recebido {args.Count}).");
        }
    }

    private static void ValidateRoundScale(int decimals)
    {
        if (decimals < -MaxDoubleRoundScale || decimals > MaxDoubleRoundScale)
        {
            throw new StrataStorageException(
                "ST4302",
                $"Escala de arredondamento {decimals} fora do intervalo permitido [-{MaxDoubleRoundScale}, {MaxDoubleRoundScale}].");
        }
    }

    private static double Pow10Double(int exponent)
    {
        double result = 1.0;
        for (int i = 0; i < exponent; i++)
        {
            result *= 10.0;
        }
        return result;
    }

    private static long ToCheckedInt64(double value, string op)
    {
        if (!double.IsFinite(value) || value != System.Math.Truncate(value) || value < (double)long.MinValue || value >= (double)long.MaxValue)
        {
            throw new StrataStorageException("ST4302", $"Argumento '{value}' deve ser um inteiro Int64 válido em {op}().");
        }
        return (long)value;
    }

    private static int ToCheckedInt32(double value, string op)
    {
        if (!double.IsFinite(value) || value != System.Math.Truncate(value) || value < int.MinValue || value > int.MaxValue)
        {
            throw new StrataStorageException("ST4302", $"Argumento '{value}' deve ser um inteiro Int32 válido em {op}().");
        }
        return (int)value;
    }

    private static ulong ToUnsignedMagnitude(long value)
    {
        return value < 0L ? unchecked((ulong)(-(value + 1L)) + 1UL) : (ulong)value;
    }

    private static double NormalizeSignedZero(double value) => value == 0.0 ? 0.0 : value;
}
