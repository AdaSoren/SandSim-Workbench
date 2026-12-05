using System.Collections.Generic;

namespace SandSim.Core;

/// <summary>
/// A scene sub-component (fuel tank, engine, hull...). A labelling of cells, not a physics type
/// (architecture §2.6). The tag is opaque to the sim.
/// </summary>
public sealed class Component
{
    public ushort Id { get; }
    public int ObjectId { get; }
    public string Tag { get; }
    public int InitialCellCount { get; internal set; }
    public double InitialMass { get; internal set; }
    public int InitialBondCount { get; internal set; }

    public Component(ushort id, int objectId, string tag)
    {
        Id = id;
        ObjectId = objectId;
        Tag = tag;
    }
}

/// <summary>Registry of components in a scene. Id 0 is reserved for "unassigned".</summary>
public sealed class ComponentRegistry
{
    private readonly List<Component> _components = new() { new Component(0, 0, "unassigned") };

    public IReadOnlyList<Component> All => _components;

    public Component Add(int objectId, string tag)
    {
        var c = new Component((ushort)_components.Count, objectId, tag);
        _components.Add(c);
        return c;
    }

    public Component this[ushort id] => _components[id];
}
