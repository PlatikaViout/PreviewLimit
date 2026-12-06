using FFXIVClientStructs.FFXIV.Client.Game;
using System.Collections.Generic;

namespace PreviewLimit.Housing;

/// <summary>
/// The placed furniture of the current house or yard. Preview copies are the same kind of object as
/// placed furniture (one vtable, one layout), which is how leftover copies are recognised.
/// </summary>
public static unsafe class Furniture
{
    /// <summary>The vtable placed furniture uses (the same as preview copies), or 0. Framework thread.</summary>
    public static nint Vtable()
    {
        foreach (var f in Instances())
        {
            var vt = SafeMemory.ReadOrZero(f);
            if (vt != 0)
                return vt;
        }

        return 0;
    }

    /// <summary>The layout instances of the placed furniture (indoor or yard). Framework thread.</summary>
    public static HashSet<nint> Instances()
    {
        var set = new HashSet<nint>();
        var manager = HousingManager.Instance();
        if (manager == null)
            return set;

        HousingObjectManager* objects = null;
        if (manager->IndoorTerritory != null)
            objects = &manager->IndoorTerritory->FurnitureManager.ObjectManager;
        else if (manager->OutdoorTerritory != null)
            objects = &manager->OutdoorTerritory->FurnitureManager.ObjectManager;

        if (objects == null)
            return set;

        foreach (var ptr in objects->ObjectArray.Objects)
        {
            var obj = (FFXIVClientStructs.FFXIV.Client.Game.Object.HousingObject*)ptr.Value;
            if (obj != null && obj->SharedGroupLayoutInstance != null)
                set.Add((nint)obj->SharedGroupLayoutInstance);
        }

        return set;
    }
}
