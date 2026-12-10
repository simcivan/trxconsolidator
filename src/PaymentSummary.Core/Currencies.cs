namespace PaymentSummary.Core;

/// <summary>Minimal ISO 4217 knowledge: code shape and number of minor-unit digits.</summary>
public static class Currencies
{
    private static readonly Dictionary<string, int> Exponents = BuildExponents();

    private static Dictionary<string, int> BuildExponents()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in "BIF CLP DJF GNF ISK JPY KMF KRW PYG RWF UGX UYI VND VUV XAF XOF XPF".Split(' ')) d[c] = 0;
        foreach (var c in "BHD IQD JOD KWD LYD OMR TND".Split(' ')) d[c] = 3;
        foreach (var c in "CLF UYW".Split(' ')) d[c] = 4;
        return d;
    }

    /// <summary>Shape check only (three ASCII upper-case letters); we deliberately do not hard-code the full ISO list.</summary>
    public static bool IsValidCode(string? code) =>
        code is { Length: 3 } && code.All(c => c is >= 'A' and <= 'Z');

    public static int MinorUnits(string code) => Exponents.TryGetValue(code, out var e) ? e : 2;
}
