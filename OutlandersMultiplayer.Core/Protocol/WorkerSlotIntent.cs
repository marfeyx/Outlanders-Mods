using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace OutlandersMultiplayer.Core.Protocol;

[DataContract]
public sealed class WorkerSlotIntent
{
    public const string CommandType = "outlanders.workers.slot";

    [DataMember(Order = 1)] public float PositionX { get; set; }
    [DataMember(Order = 2)] public float PositionY { get; set; }
    [DataMember(Order = 3)] public int BuildingCategory { get; set; }
    [DataMember(Order = 4)] public int BuildingKey { get; set; }
    [DataMember(Order = 5)] public int Delta { get; set; }
    [DataMember(Order = 6, EmitDefaultValue = false)] public WorkerIdentity? Worker { get; set; }
    [DataMember(Order = 7, EmitDefaultValue = false)] public ulong PlacementId { get; set; }

    public string ToJson()
    {
        Validate();
        using var stream = new MemoryStream();
        new DataContractJsonSerializer(typeof(WorkerSlotIntent)).WriteObject(stream, this);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static WorkerSlotIntent FromJson(string payload)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        var intent = new DataContractJsonSerializer(typeof(WorkerSlotIntent)).ReadObject(stream) as WorkerSlotIntent
            ?? throw new InvalidDataException("The worker slot command is invalid.");
        intent.Validate();
        return intent;
    }

    private void Validate()
    {
        if (!float.IsFinite(PositionX) || !float.IsFinite(PositionY) ||
            Math.Abs(PositionX) > 1_000_000 || Math.Abs(PositionY) > 1_000_000 ||
            BuildingCategory <= 0 || BuildingKey < 0 || Delta is not (1 or -1))
            throw new InvalidDataException("Invalid workplace or slot change.");
        if (Worker != null && (Delta == 1 || !float.IsFinite(Worker.Birth)))
            throw new InvalidDataException("Invalid worker identity.");
    }
}

[DataContract]
public sealed class WorkerIdentity
{
    [DataMember(Order = 1)] public int NameKey { get; set; }
    [DataMember(Order = 2)] public int Civilization { get; set; }
    [DataMember(Order = 3)] public int NameValue { get; set; }
    [DataMember(Order = 4)] public float Birth { get; set; }
}

