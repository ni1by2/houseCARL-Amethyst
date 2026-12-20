using System.Text.Json;

namespace HousecarlCore;

/// <summary>Approved engine-1 producer contracts and their pinned API-13 readers.</summary>
internal static class AmethystReaderContracts
{
    internal sealed record Reader(int Schema, ulong Rules, ulong[] ProducerRules, string Variable, string Filename);

    static readonly Reader[] Readers = Load();
    static readonly Dictionary<(int Schema, ulong Rules), Reader> ByProducer = Readers
        .SelectMany(reader => reader.ProducerRules.Select(rules => (Key: (reader.Schema, rules), Reader: reader)))
        .ToDictionary(entry => entry.Key, entry => entry.Reader);

    internal static Reader? Find(int schema, ulong rules) => ByProducer.GetValueOrDefault((schema, rules));

    internal static string Supported { get; } = string.Join("; ", Readers.GroupBy(reader => reader.Schema)
        .Select(group => $"schema {group.Key}/rules {string.Join(", ", group.SelectMany(reader => reader.ProducerRules))}"));

    static Reader[] Load()
    {
        using var stream = typeof(AmethystReaderContracts).Assembly
            .GetManifestResourceStream("HousecarlCore.amethyst-readers.json")
            ?? throw new InvalidOperationException("embedded Amethyst reader contracts are missing");
        return JsonSerializer.Deserialize<Reader[]>(stream)
            ?? throw new InvalidOperationException("embedded Amethyst reader contracts are empty");
    }
}
