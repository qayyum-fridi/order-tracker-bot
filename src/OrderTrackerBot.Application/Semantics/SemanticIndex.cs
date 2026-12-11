using System.Collections.Concurrent;
using OrderTrackerBot.Application.Ai;

namespace OrderTrackerBot.Application.Semantics;

public enum SemanticKind { None, Auto, Choices }

/// <summary>Outcome of a meaning lookup. <see cref="Indexes"/> point into the candidate list the caller passed in.</summary>
public sealed record SemanticHit(SemanticKind Kind, IReadOnlyList<int> Indexes, double Score)
{
    public static readonly SemanticHit NoMatch = new(SemanticKind.None, Array.Empty<int>(), 0);
}

public static class SemanticThresholds
{
    /// <summary>At or above this similarity the candidate is taken without asking.</summary>
    public const double AutoMatch = 0.82;
    /// <summary>From this similarity up to <see cref="AutoMatch"/>, the best candidates are offered as choices.</summary>
    public const double ChoiceMin = 0.68;
    public const int ChoiceCount = 2;
}

public static class EmbeddingMath
{
    public static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    /// <summary>Pure decision: auto-match the best candidate, offer the top two in the choice band, or nothing.</summary>
    public static SemanticHit Classify(float[] query, IReadOnlyList<float[]> candidates)
    {
        if (query.Length == 0 || candidates.Count == 0) return SemanticHit.NoMatch;
        var ranked = candidates.Select((v, i) => (Index: i, Score: Cosine(query, v))).OrderByDescending(x => x.Score).ThenBy(x => x.Index).ToList();
        var best = ranked[0];
        if (best.Score >= SemanticThresholds.AutoMatch) return new SemanticHit(SemanticKind.Auto, new[] { best.Index }, best.Score);
        if (best.Score < SemanticThresholds.ChoiceMin) return SemanticHit.NoMatch;
        var choices = ranked.TakeWhile(x => x.Score >= SemanticThresholds.ChoiceMin).Take(SemanticThresholds.ChoiceCount).ToList();
        return new SemanticHit(SemanticKind.Choices, choices.Select(c => c.Index).ToList(), best.Score);
    }
}

/// <summary>
/// Meaning-based lookup of a seller's products and customers. Vectors are cached per seller and per text, so an unchanged label is
/// embedded once and a new or renamed one is embedded on its next lookup (no save hook needed). Every cache key carries the seller id:
/// one shopkeeper's labels and vectors are never offered to another.
/// </summary>
public sealed class SemanticIndex
{
    private const int MaxCachedVectors = 20_000;
    private const int EmbedBatch = 256;

    private readonly IAiOrderAssistant _ai;
    private readonly ConcurrentDictionary<(int SellerId, string Text), float[]> _vectors = new();

    public SemanticIndex(IAiOrderAssistant ai) => _ai = ai;

    /// <summary>Finds the label that means the same as <paramref name="query"/>. Returns <see cref="SemanticHit.NoMatch"/> when embeddings are unavailable.</summary>
    public async Task<SemanticHit> MatchAsync(int sellerId, string query, IReadOnlyList<string> labels, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || labels.Count == 0) return SemanticHit.NoMatch;

        // Bounded memory: a full cache is dropped whole, which costs one re-embed per label on the next lookups.
        if (_vectors.Count > MaxCachedVectors) _vectors.Clear();
        var missing = labels.Where(l => !string.IsNullOrWhiteSpace(l) && !_vectors.ContainsKey((sellerId, l))).Distinct().ToList();
        if (!_vectors.ContainsKey((sellerId, query))) missing.Insert(0, query);

        for (var start = 0; start < missing.Count; start += EmbedBatch)
        {
            var batch = missing.Skip(start).Take(EmbedBatch).ToList();
            var vectors = await _ai.EmbedAsync(batch, ct);
            if (vectors is null || vectors.Count != batch.Count) return SemanticHit.NoMatch;
            for (var i = 0; i < batch.Count; i++) _vectors[(sellerId, batch[i])] = vectors[i];
        }

        if (!_vectors.TryGetValue((sellerId, query), out var queryVector)) return SemanticHit.NoMatch;
        var candidates = labels.Select(l => _vectors.TryGetValue((sellerId, l ?? ""), out var v) ? v : Array.Empty<float>()).ToList();
        // Candidates without a vector can never win: they are kept in place so indexes still line up with the caller's list.
        var scored = candidates.Select(v => v.Length == queryVector.Length ? v : new float[queryVector.Length]).ToList();
        return EmbeddingMath.Classify(queryVector, scored);
    }
}
