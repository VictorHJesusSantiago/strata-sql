using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Math;

public enum AngleUnit
{
    Radians = 1,
    Degrees = 2,
    Gradians = 3
}

/// <summary>
/// Avaliador trigonométrico e hiperbólico SQL: funções em radianos e graus com redução
/// modular exata de quadrantes (SIND/COSD/TAND/COTD), funções inversas e conversões angulares.
/// </summary>
public sealed class TrigonometricEvaluator
{
    private const double DegreesPerRadian = 180.0 / System.Math.PI;
    private const double RadiansPerDegree = System.Math.PI / 180.0;
    private const double GradiansPerCircle = 400.0;
    private const double DegreesPerCircle = 360.0;
    private const double RadiansPerCircle = 2.0 * System.Math.PI;

    public static TrigonometricEvaluator Default { get; } = new(AngleUnit.Radians);

    private readonly AngleUnit _defaultUnit;

    public TrigonometricEvaluator(AngleUnit defaultUnit = AngleUnit.Radians)
    {
        if (!Enum.IsDefined(defaultUnit))
        {
            throw new StrataStorageException("ST4310", $"Unidade angular inválida: {defaultUnit}.");
        }
        _defaultUnit = defaultUnit;
    }

    public AngleUnit DefaultUnit => _defaultUnit;

    public static double Radians(double degrees) => degrees * RadiansPerDegree;

    public static double? Radians(double? degrees) => degrees.HasValue ? Radians(degrees.Value) : null;

    public static double Degrees(double radians) => radians * DegreesPerRadian;

    public static double? Degrees(double? radians) => radians.HasValue ? Degrees(radians.Value) : null;

    public static double ConvertAngle(double value, AngleUnit from, AngleUnit to)
    {
        if (!Enum.IsDefined(from) || !Enum.IsDefined(to))
        {
            throw new StrataStorageException("ST4310", $"Unidade angular inválida na conversão ({from} -> {to}).");
        }
        if (from == to || double.IsNaN(value) || double.IsInfinity(value))
        {
            return value;
        }

        double inRadians = from switch
        {
            AngleUnit.Radians => value,
            AngleUnit.Degrees => value * RadiansPerDegree,
            AngleUnit.Gradians => value * (System.Math.PI / 200.0),
            _ => value
        };

        return to switch
        {
            AngleUnit.Radians => inRadians,
            AngleUnit.Degrees => inRadians * DegreesPerRadian,
            AngleUnit.Gradians => inRadians * (200.0 / System.Math.PI),
            _ => inRadians
        };
    }

    public static double NormalizeAngle(double value, AngleUnit unit = AngleUnit.Radians)
    {
        if (!Enum.IsDefined(unit))
        {
            throw new StrataStorageException("ST4310", $"Unidade angular inválida: {unit}.");
        }
        if (!double.IsFinite(value))
        {
            throw new StrataStorageException("ST4311", $"Ângulo '{value}' deve ser finito para normalização.");
        }

        double period = unit switch
        {
            AngleUnit.Radians => RadiansPerCircle,
            AngleUnit.Degrees => DegreesPerCircle,
            AngleUnit.Gradians => GradiansPerCircle,
            _ => RadiansPerCircle
        };

        double wrapped = value % period;
        if (wrapped < 0.0)
        {
            wrapped += period;
        }
        return wrapped == period || wrapped == 0.0 ? 0.0 : wrapped;
    }

    public double EvaluateSin(double angle) =>
        _defaultUnit == AngleUnit.Degrees ? SinDeg(angle) : Sin(ConvertAngle(angle, _defaultUnit, AngleUnit.Radians));

    public double EvaluateCos(double angle) =>
        _defaultUnit == AngleUnit.Degrees ? CosDeg(angle) : Cos(ConvertAngle(angle, _defaultUnit, AngleUnit.Radians));

    public double EvaluateTan(double angle) =>
        _defaultUnit == AngleUnit.Degrees ? TanDeg(angle) : Tan(ConvertAngle(angle, _defaultUnit, AngleUnit.Radians));

    public static double Sin(double radians)
    {
        if (double.IsNaN(radians))
        {
            return double.NaN;
        }
        if (double.IsInfinity(radians))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para SIN().");
        }
        return NormalizeZero(System.Math.Sin(radians));
    }

    public static double? Sin(double? radians) => radians.HasValue ? Sin(radians.Value) : null;

    public static double Cos(double radians)
    {
        if (double.IsNaN(radians))
        {
            return double.NaN;
        }
        if (double.IsInfinity(radians))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para COS().");
        }
        return NormalizeZero(System.Math.Cos(radians));
    }

    public static double? Cos(double? radians) => radians.HasValue ? Cos(radians.Value) : null;

    public static double Tan(double radians)
    {
        if (double.IsNaN(radians))
        {
            return double.NaN;
        }
        if (double.IsInfinity(radians))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para TAN().");
        }
        return NormalizeZero(System.Math.Tan(radians));
    }

    public static double? Tan(double? radians) => radians.HasValue ? Tan(radians.Value) : null;

    public static double Cot(double radians)
    {
        if (double.IsNaN(radians))
        {
            return double.NaN;
        }
        if (double.IsInfinity(radians))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para COT().");
        }
        double sinVal = System.Math.Sin(radians);
        if (sinVal == 0.0)
        {
            throw new StrataStorageException("ST4313", $"Singularidade (divisão por zero) em COT({radians}).");
        }
        return NormalizeZero(System.Math.Cos(radians) / sinVal);
    }

    public static double? Cot(double? radians) => radians.HasValue ? Cot(radians.Value) : null;

    public static double SinDeg(double degrees)
    {
        if (double.IsNaN(degrees))
        {
            return double.NaN;
        }
        if (double.IsInfinity(degrees))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para SIND().");
        }

        double mod = NormalizeAngle(degrees, AngleUnit.Degrees);
        int quadrant = (int)System.Math.Floor(mod / 90.0);
        double offset = mod - (quadrant * 90.0);

        double magnitude = offset switch
        {
            0.0 => (quadrant & 1) == 0 ? 0.0 : 1.0,
            30.0 when quadrant is 0 or 2 => 0.5,
            60.0 when quadrant is 1 or 3 => 0.5,
            _ => ComputeReducedQuarterSinCos(quadrant, offset)
        };

        return NormalizeZero(quadrant >= 2 ? -magnitude : magnitude);
    }

    public static double? SinDeg(double? degrees) => degrees.HasValue ? SinDeg(degrees.Value) : null;

    public static double CosDeg(double degrees)
    {
        if (double.IsNaN(degrees))
        {
            return double.NaN;
        }
        if (double.IsInfinity(degrees))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para COSD().");
        }

        double mod = NormalizeAngle(degrees, AngleUnit.Degrees);
        int quadrant = (int)System.Math.Floor(mod / 90.0);
        double offset = mod - (quadrant * 90.0);

        double absCos = offset switch
        {
            0.0 => (quadrant & 1) == 0 ? 1.0 : 0.0,
            60.0 when (quadrant & 1) == 0 => 0.5,
            30.0 when (quadrant & 1) == 1 => 0.5,
            _ => (quadrant & 1) == 0
                ? ComputeQuarterCos(offset)
                : ComputeQuarterSin(offset)
        };

        bool negative = quadrant == 1 || quadrant == 2;
        return NormalizeZero(negative && absCos != 0.0 ? -absCos : absCos);
    }

    public static double? CosDeg(double? degrees) => degrees.HasValue ? CosDeg(degrees.Value) : null;

    public static double TanDeg(double degrees)
    {
        if (double.IsNaN(degrees))
        {
            return double.NaN;
        }
        if (double.IsInfinity(degrees))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para TAND().");
        }

        double mod = NormalizeAngle(degrees, AngleUnit.Degrees);
        if (mod == 90.0 || mod == 270.0)
        {
            throw new StrataStorageException("ST4313", $"TAND({degrees}) indefinida em múltiplo ímpar de 90 graus.");
        }
        if (mod == 0.0 || mod == 180.0)
        {
            return 0.0;
        }
        if (mod == 45.0 || mod == 225.0)
        {
            return 1.0;
        }
        if (mod == 135.0 || mod == 315.0)
        {
            return -1.0;
        }

        return NormalizeZero(SinDeg(mod) / CosDeg(mod));
    }

    public static double? TanDeg(double? degrees) => degrees.HasValue ? TanDeg(degrees.Value) : null;

    public static double CotDeg(double degrees)
    {
        if (double.IsNaN(degrees))
        {
            return double.NaN;
        }
        if (double.IsInfinity(degrees))
        {
            throw new StrataStorageException("ST4311", "Argumento infinito inválido para COTD().");
        }

        double mod = NormalizeAngle(degrees, AngleUnit.Degrees);
        if (mod == 0.0 || mod == 180.0)
        {
            throw new StrataStorageException("ST4313", $"COTD({degrees}) indefinida em múltiplo de 180 graus.");
        }
        if (mod == 90.0 || mod == 270.0)
        {
            return 0.0;
        }
        if (mod == 45.0 || mod == 225.0)
        {
            return 1.0;
        }
        if (mod == 135.0 || mod == 315.0)
        {
            return -1.0;
        }

        return NormalizeZero(CosDeg(mod) / SinDeg(mod));
    }

    public static double? CotDeg(double? degrees) => degrees.HasValue ? CotDeg(degrees.Value) : null;

    public static double Asin(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value < -1.0 || value > 1.0)
        {
            throw new StrataStorageException("ST4312", $"ASIN({value}) fora do domínio válido [-1, 1].");
        }
        return NormalizeZero(System.Math.Asin(value));
    }

    public static double? Asin(double? value) => value.HasValue ? Asin(value.Value) : null;

    public static double Acos(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value < -1.0 || value > 1.0)
        {
            throw new StrataStorageException("ST4312", $"ACOS({value}) fora do domínio válido [-1, 1].");
        }
        return NormalizeZero(System.Math.Acos(value));
    }

    public static double? Acos(double? value) => value.HasValue ? Acos(value.Value) : null;

    public static double Atan(double value) => double.IsNaN(value) ? double.NaN : NormalizeZero(System.Math.Atan(value));

    public static double? Atan(double? value) => value.HasValue ? Atan(value.Value) : null;

    public static double Atan2(double y, double x)
    {
        if (double.IsNaN(y) || double.IsNaN(x))
        {
            return double.NaN;
        }
        return NormalizeZero(System.Math.Atan2(y, x));
    }

    public static double? Atan2(double? y, double? x) => y.HasValue && x.HasValue ? Atan2(y.Value, x.Value) : null;

    public static double AsinDeg(double value)
    {
        if (value == 1.0)
        {
            return 90.0;
        }
        if (value == -1.0)
        {
            return -90.0;
        }
        if (value == 0.5)
        {
            return 30.0;
        }
        if (value == -0.5)
        {
            return -30.0;
        }
        if (value == 0.0)
        {
            return 0.0;
        }
        return NormalizeZero(Degrees(Asin(value)));
    }

    public static double AcosDeg(double value)
    {
        if (value == 1.0)
        {
            return 0.0;
        }
        if (value == 0.5)
        {
            return 60.0;
        }
        if (value == 0.0)
        {
            return 90.0;
        }
        if (value == -0.5)
        {
            return 120.0;
        }
        if (value == -1.0)
        {
            return 180.0;
        }
        return NormalizeZero(Degrees(Acos(value)));
    }

    public static double AtanDeg(double value)
    {
        if (value == 1.0)
        {
            return 45.0;
        }
        if (value == -1.0)
        {
            return -45.0;
        }
        return NormalizeZero(Degrees(Atan(value)));
    }

    public static double Atan2Deg(double y, double x) => NormalizeZero(Degrees(Atan2(y, x)));

    public static double Sinh(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        double res = System.Math.Sinh(value);
        if (double.IsFinite(value) && double.IsInfinity(res))
        {
            throw new StrataStorageException("ST4314", $"Overflow aritmético ao calcular SINH({value}).");
        }
        return NormalizeZero(res);
    }

    public static double Cosh(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        double res = System.Math.Cosh(value);
        if (double.IsFinite(value) && double.IsInfinity(res))
        {
            throw new StrataStorageException("ST4314", $"Overflow aritmético ao calcular COSH({value}).");
        }
        return res;
    }

    public static double Tanh(double value) => double.IsNaN(value) ? double.NaN : NormalizeZero(System.Math.Tanh(value));

    public static double Asinh(double value) => double.IsNaN(value) ? double.NaN : NormalizeZero(System.Math.Asinh(value));

    public static double Acosh(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value < 1.0)
        {
            throw new StrataStorageException("ST4312", $"ACOSH({value}) requer argumento >= 1.0.");
        }
        return NormalizeZero(System.Math.Acosh(value));
    }

    public static double Atanh(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }
        if (value == 1.0 || value == -1.0)
        {
            throw new StrataStorageException("ST4313", $"Singularidade em ATANH({value}) nos extremos ±1.");
        }
        if (value < -1.0 || value > 1.0)
        {
            throw new StrataStorageException("ST4312", $"ATANH({value}) fora do domínio aberto (-1, 1).");
        }
        return NormalizeZero(System.Math.Atanh(value));
    }

    public static double? Evaluate(string functionName, IReadOnlyList<double?> arguments)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new StrataStorageException("ST4315", "Nome da função trigonométrica não pode ser vazio.");
        }
        ArgumentNullException.ThrowIfNull(arguments);

        string op = functionName.Trim().ToUpperInvariant();
        int expectedArity = op is "ATAN2" or "ATAN2D" ? 2 : 1;
        if (!IsSupportedFunction(op))
        {
            throw new StrataStorageException("ST4315", $"Função trigonométrica desconhecida: '{functionName}'.");
        }
        if (arguments.Count != expectedArity)
        {
            throw new StrataStorageException("ST4315", $"Função {op} espera {expectedArity} argumento(s) (recebido {arguments.Count}).");
        }

        if (expectedArity == 2)
        {
            if (!arguments[0].HasValue || !arguments[1].HasValue)
            {
                return null;
            }
            return op == "ATAN2"
                ? Atan2(arguments[0]!.Value, arguments[1]!.Value)
                : Atan2Deg(arguments[0]!.Value, arguments[1]!.Value);
        }

        if (!arguments[0].HasValue)
        {
            return null;
        }

        double x = arguments[0]!.Value;
        return op switch
        {
            "SIN" => Sin(x),
            "COS" => Cos(x),
            "TAN" => Tan(x),
            "COT" => Cot(x),
            "SIND" => SinDeg(x),
            "COSD" => CosDeg(x),
            "TAND" => TanDeg(x),
            "COTD" => CotDeg(x),
            "ASIN" => Asin(x),
            "ACOS" => Acos(x),
            "ATAN" => Atan(x),
            "ASIND" => AsinDeg(x),
            "ACOSD" => AcosDeg(x),
            "ATAND" => AtanDeg(x),
            "SINH" => Sinh(x),
            "COSH" => Cosh(x),
            "TANH" => Tanh(x),
            "ASINH" => Asinh(x),
            "ACOSH" => Acosh(x),
            "ATANH" => Atanh(x),
            "RADIANS" => Radians(x),
            "DEGREES" => Degrees(x),
            _ => throw new StrataStorageException("ST4315", $"Função trigonométrica desconhecida: '{functionName}'.")
        };
    }

    private static bool IsSupportedFunction(string op) => op is
        "SIN" or "COS" or "TAN" or "COT" or
        "SIND" or "COSD" or "TAND" or "COTD" or
        "ASIN" or "ACOS" or "ATAN" or "ATAN2" or
        "ASIND" or "ACOSD" or "ATAND" or "ATAN2D" or
        "SINH" or "COSH" or "TANH" or "ASINH" or "ACOSH" or "ATANH" or
        "RADIANS" or "DEGREES";

    private static double ComputeReducedQuarterSinCos(int quadrant, double offset)
    {
        return (quadrant & 1) == 0 ? ComputeQuarterSin(offset) : ComputeQuarterCos(offset);
    }

    private static double ComputeQuarterSin(double offset)
    {
        return offset <= 45.0
            ? System.Math.Sin(offset * RadiansPerDegree)
            : System.Math.Cos((90.0 - offset) * RadiansPerDegree);
    }

    private static double ComputeQuarterCos(double offset)
    {
        return offset <= 45.0
            ? System.Math.Cos(offset * RadiansPerDegree)
            : System.Math.Sin((90.0 - offset) * RadiansPerDegree);
    }

    private static double NormalizeZero(double value) => value == 0.0 ? 0.0 : value;
}
