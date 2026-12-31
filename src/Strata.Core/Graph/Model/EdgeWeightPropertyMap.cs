using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Model;

public enum WeightPolicy
{
    AllowNegative,
    NonNegative,
    StrictlyPositive
}

public readonly record struct WeightStats(
    int Count,
    double Min,
    double Max,
    double Sum,
    double Average,
    int NegativeCount,
    int ZeroCount);

public sealed class EdgeWeightPropertyMap
{
    public const string DefaultLayerName = "default";

    private readonly Dictionary<string, Dictionary<long, double>> _layers = new(StringComparer.OrdinalIgnoreCase);

    public EdgeWeightPropertyMap(double defaultWeight = 1.0, WeightPolicy policy = WeightPolicy.AllowNegative)
    {
        ValidateWeight(defaultWeight, policy);
        DefaultWeight = defaultWeight;
        Policy = policy;
        _layers[DefaultLayerName] = new Dictionary<long, double>();
    }

    public double DefaultWeight { get; }
    public WeightPolicy Policy { get; }
    public int LayerCount => _layers.Count;

    public EdgeWeightPropertyMap SetWeight(long edgeId, double weight, string? layer = null)
    {
        ValidateWeight(weight, Policy);
        Dictionary<long, double> map = GetOrCreateLayer(layer);
        map[edgeId] = weight;
        return this;
    }

    public EdgeWeightPropertyMap SetWeights(IEnumerable<KeyValuePair<long, double>> weights, string? layer = null)
    {
        ArgumentNullException.ThrowIfNull(weights);
        Dictionary<long, double> map = GetOrCreateLayer(layer);
        foreach (KeyValuePair<long, double> entry in weights)
        {
            ValidateWeight(entry.Value, Policy);
            map[entry.Key] = entry.Value;
        }
        return this;
    }

    public double GetWeight(long edgeId, string? layer = null)
    {
        if (TryGetWeight(edgeId, out double value, layer))
            return value;
        return DefaultWeight;
    }

    public bool TryGetWeight(long edgeId, out double weight, string? layer = null)
    {
        string key = NormalizeLayer(layer);
        if (_layers.TryGetValue(key, out Dictionary<long, double>? map) && map.TryGetValue(edgeId, out weight))
            return true;
        weight = DefaultWeight;
        return false;
    }

    public bool RemoveWeight(long edgeId, string? layer = null)
    {
        string key = NormalizeLayer(layer);
        return _layers.TryGetValue(key, out Dictionary<long, double>? map) && map.Remove(edgeId);
    }

    public bool HasLayer(string layer) =>
        !string.IsNullOrWhiteSpace(layer) && _layers.ContainsKey(layer.Trim());

    public IReadOnlyList<string> GetLayers() => _layers.Keys.ToList();

    public bool RemoveLayer(string layer)
    {
        string key = NormalizeLayer(layer);
        if (string.Equals(key, DefaultLayerName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cannot remove the default weight layer.");
        return _layers.Remove(key);
    }

    public void Clear(string? layer = null)
    {
        if (layer is null)
        {
            foreach (Dictionary<long, double> map in _layers.Values)
                map.Clear();
            return;
        }
        if (_layers.TryGetValue(NormalizeLayer(layer), out Dictionary<long, double>? target))
            target.Clear();
    }

    public double[] ProjectOntoCsr(CsrGraph graph, string? layer = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        string key = NormalizeLayer(layer);
        _layers.TryGetValue(key, out Dictionary<long, double>? map);

        ReadOnlySpan<long> edgeIds = graph.EdgeIds;
        ReadOnlySpan<double> fallbackWeights = graph.Weights;
        var projected = new double[edgeIds.Length];

        for (int i = 0; i < edgeIds.Length; i++)
        {
            if (map is not null && map.TryGetValue(edgeIds[i], out double overrideWeight))
                projected[i] = overrideWeight;
            else
                projected[i] = double.IsFinite(fallbackWeights[i]) ? fallbackWeights[i] : DefaultWeight;
        }
        return projected;
    }

    public double ComputeWeightedCombination(long edgeId, IReadOnlyDictionary<string, double> layerFactors)
    {
        ArgumentNullException.ThrowIfNull(layerFactors);
        if (layerFactors.Count == 0)
            return DefaultWeight;

        double total = 0.0;
        foreach (KeyValuePair<string, double> pair in layerFactors)
        {
            if (!double.IsFinite(pair.Value))
                throw new ArgumentOutOfRangeException(nameof(layerFactors), $"Factor for layer '{pair.Key}' must be finite.");
            total += GetWeight(edgeId, pair.Key) * pair.Value;
        }
        return total;
    }

    public bool HasNegativeWeights(string? layer = null)
    {
        if (!_layers.TryGetValue(NormalizeLayer(layer), out Dictionary<long, double>? map))
            return false;
        foreach (double weight in map.Values)
        {
            if (weight < 0.0)
                return true;
        }
        return false;
    }

    public WeightStats ComputeStats(string? layer = null)
    {
        if (!_layers.TryGetValue(NormalizeLayer(layer), out Dictionary<long, double>? map) || map.Count == 0)
            return new WeightStats(0, 0.0, 0.0, 0.0, 0.0, 0, 0);

        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double sum = 0.0;
        int negative = 0;
        int zero = 0;

        foreach (double value in map.Values)
        {
            if (value < min) min = value;
            if (value > max) max = value;
            sum += value;
            if (value < 0.0) negative++;
            else if (value == 0.0) zero++;
        }

        return new WeightStats(map.Count, min, max, sum, sum / map.Count, negative, zero);
    }

    private Dictionary<long, double> GetOrCreateLayer(string? layer)
    {
        string key = NormalizeLayer(layer);
        if (!_layers.TryGetValue(key, out Dictionary<long, double>? map))
        {
            map = new Dictionary<long, double>();
            _layers[key] = map;
        }
        return map;
    }

    private static string NormalizeLayer(string? layer) =>
        string.IsNullOrWhiteSpace(layer) ? DefaultLayerName : layer.Trim();

    private static void ValidateWeight(double weight, WeightPolicy policy)
    {
        if (!double.IsFinite(weight))
            throw new ArgumentOutOfRangeException(nameof(weight), "Edge weight must be finite.");
        if (policy == WeightPolicy.NonNegative && weight < 0.0)
            throw new ArgumentOutOfRangeException(nameof(weight), $"Weight {weight} violates NonNegative policy.");
        if (policy == WeightPolicy.StrictlyPositive && weight <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(weight), $"Weight {weight} violates StrictlyPositive policy.");
    }
}
