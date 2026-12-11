using Moq;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Semantics;
using Xunit;

namespace OrderTrackerBot.Tests;

public class SemanticIndexTests
{
    // A tiny fake "meaning space": each text has a hand-picked vector, so the similarities are known exactly.
    private static readonly Dictionary<string, float[]> Vectors = new()
    {
        ["Men's Cotton Suit"] = new float[] { 1, 0, 0 },
        ["Kids Frock"] = new float[] { 0, 1, 0 },
        ["mardana cotton jora"] = new float[] { 0.95f, 0.1f, 0 }, // a synonym: close to the suit only
        ["kuch aur"] = new float[] { 0, 0, 1 },                   // unrelated to both products
        ["medium"] = new float[] { 0.7f, 0.7f, 0 },               // in the choice band for both products
    };

    private static Mock<IAiOrderAssistant> Embedder(List<IReadOnlyList<string>>? calls = null)
    {
        var mock = new Mock<IAiOrderAssistant>();
        mock.Setup(a => a.EmbedAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<string> texts, CancellationToken _) => calls?.Add(texts))
            .ReturnsAsync((IReadOnlyList<string> texts, CancellationToken _) => (IReadOnlyList<float[]>)texts.Select(t => Vectors[t]).ToList());
        return mock;
    }

    [Fact]
    public void Similarity_at_or_above_082_is_taken_without_asking()
    {
        var hit = EmbeddingMath.Classify(new float[] { 0.95f, 0.1f, 0 }, new[] { Vectors["Men's Cotton Suit"], Vectors["Kids Frock"] });

        Assert.Equal(SemanticKind.Auto, hit.Kind);
        Assert.Equal(new[] { 0 }, hit.Indexes);
    }

    [Fact]
    public void Similarity_in_the_middle_band_offers_the_top_two_candidates()
    {
        var hit = EmbeddingMath.Classify(Vectors["medium"], new[] { Vectors["Men's Cotton Suit"], Vectors["Kids Frock"] });

        Assert.Equal(SemanticKind.Choices, hit.Kind);
        Assert.Equal(2, hit.Indexes.Count);
    }

    [Fact]
    public void Similarity_below_068_is_no_match()
    {
        var hit = EmbeddingMath.Classify(Vectors["kuch aur"], new[] { Vectors["Men's Cotton Suit"], Vectors["Kids Frock"] });

        Assert.Equal(SemanticKind.None, hit.Kind);
    }

    [Fact]
    public async Task A_synonym_matches_the_product_it_means()
    {
        var index = new SemanticIndex(Embedder().Object);

        var hit = await index.MatchAsync(1, "mardana cotton jora", new[] { "Kids Frock", "Men's Cotton Suit" });

        Assert.Equal(SemanticKind.Auto, hit.Kind);
        Assert.Equal(new[] { 1 }, hit.Indexes); // indexes point into the list the caller passed
    }

    [Fact]
    public async Task Embeddings_unavailable_means_no_match_and_no_guess()
    {
        var mock = new Mock<IAiOrderAssistant>();
        mock.Setup(a => a.EmbedAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<float[]>?)null);

        var hit = await new SemanticIndex(mock.Object).MatchAsync(1, "mardana cotton jora", new[] { "Men's Cotton Suit" });

        Assert.Equal(SemanticKind.None, hit.Kind);
    }

    [Fact]
    public async Task Unchanged_labels_are_embedded_once_and_not_again_on_the_next_lookup()
    {
        var calls = new List<IReadOnlyList<string>>();
        var index = new SemanticIndex(Embedder(calls).Object);
        var labels = new[] { "Men's Cotton Suit", "Kids Frock" };

        await index.MatchAsync(1, "mardana cotton jora", labels);
        await index.MatchAsync(1, "mardana cotton jora", labels);

        Assert.Single(calls);
        Assert.Contains("Men's Cotton Suit", calls[0]);
    }

    [Fact]
    public async Task A_shopkeepers_labels_are_never_offered_to_another_shopkeeper()
    {
        var calls = new List<IReadOnlyList<string>>();
        var index = new SemanticIndex(Embedder(calls).Object);

        // Seller 1 has the suit; seller 2 has only a frock. The same synonym must not reach seller 1's suit from seller 2's shop.
        await index.MatchAsync(1, "mardana cotton jora", new[] { "Men's Cotton Suit" });
        var forSeller2 = await index.MatchAsync(2, "mardana cotton jora", new[] { "Kids Frock" });

        Assert.Equal(SemanticKind.None, forSeller2.Kind);
        // Seller 2's lookup embeds seller 2's own label again; the suit is not reused from seller 1's cache entry.
        Assert.Contains(calls, c => c.Contains("Kids Frock"));
        Assert.Equal(1, calls.Count(c => c.Contains("Men's Cotton Suit")));
    }

    [Fact]
    public void Empty_candidate_list_or_empty_query_is_no_match()
    {
        Assert.Equal(SemanticKind.None, EmbeddingMath.Classify(new float[] { 1, 0, 0 }, Array.Empty<float[]>()).Kind);
        Assert.Equal(SemanticKind.None, EmbeddingMath.Classify(Array.Empty<float>(), new[] { Vectors["Kids Frock"] }).Kind);
    }
}
