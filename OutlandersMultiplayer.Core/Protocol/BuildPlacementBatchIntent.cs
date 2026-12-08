using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace OutlandersMultiplayer.Core.Protocol;

[DataContract]
public sealed class BuildPlacementBatchIntent
{
    public const string CommandType = "outlanders.build.drag";
    public const int MaxPlacements = 128;

    [DataMember(Order = 1)]
    public BuildPlacementIntent[] Placements { get; set; } = Array.Empty<BuildPlacementIntent>();

    public string ToJson()
    {
        Validate();
        var serializer = new DataContractJsonSerializer(typeof(BuildPlacementBatchIntent));
        using var stream = new MemoryStream();
        serializer.WriteObject(stream, this);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static BuildPlacementBatchIntent FromJson(string json)
    {
        var serializer = new DataContractJsonSerializer(typeof(BuildPlacementBatchIntent));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var batch = serializer.ReadObject(stream) as BuildPlacementBatchIntent
            ?? throw new InvalidDataException("Invalid building drag.");
        batch.Validate();
        return batch;
    }

    private void Validate()
    {
        if (Placements == null || Placements.Length is < 1 or > MaxPlacements)
            throw new InvalidDataException("Invalid number of tiles in the building drag.");
        var first = Placements[0] ?? throw new InvalidDataException("Missing building placement.");
        var positions = new HashSet<(float, float)>();
        foreach (var placement in Placements)
        {
            if (placement == null) throw new InvalidDataException("Missing building placement.");
            placement.Validate();
            if (placement.Category != first.Category || placement.Key != first.Key ||
                placement.SizeX != first.SizeX || placement.SizeY != first.SizeY ||
                placement.Rotation != first.Rotation || !positions.Add((placement.PositionX, placement.PositionY)))
                throw new InvalidDataException("A building drag must contain distinct tiles for the same blueprint.");
        }
    }
}
