/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using Microsoft.AspNetCore.Components;

namespace SQLTriage.Tests.IlWriteArmSpecimens;

// Specimens for the IL write arm's own facts (lane bundle-census-blind-spots fix round 1, FR2 and FR5; the facts are
// RbacPageGateCensusTests.IlWriteArm_StaticFieldStore_IsAWrite and its siblings). Each type is TOP-LEVEL on purpose:
// the arm decides "the component's own member" by the outermost declaring type (U3IlGraph.Root), so a specimen
// nested in the test class would read every one of its members as a member of that class. No type here is
// registered anywhere: the facts hand the arm their own singleton list (SpecimenShared only). The C14 fact reads
// THIS file's text for the page coverage rules, so the method names below are unique in it.

/// <summary>A component-like type: two <c>[Inject]</c> properties and one handler per shape row.</summary>
internal sealed class SpecimenPage
{
    [Inject] internal SpecimenShared Shared { get; set; } = null!;

    [Inject] internal IServiceProvider Services { get; set; } = null!;

    private SpecimenUserState UserState { get; } = new();

    // FR2 row (a): an stsfld to a static field of the assembly is a write.
    internal void WriteStatic()
    {
        SpecimenStatics.Cache = "x";
    }

    // FR2 row (b): a setter on an unregistered model whose receiver is a getter on a shared type is a write.
    internal void WriteThroughShared()
    {
        Shared.Current.Name = "x";
    }

    // FR2 row (c): the same setter on a model held in a local is not.
    internal void WriteLocalModel()
    {
        var model = new SpecimenModel();
        model.Name = "x";
    }

    // FR2 row (d): an unregistered type handed to GetService(typeof(T)) is shared, so a call on it is a write.
    internal void LocateAndSave()
    {
        var located = (SpecimenLocated)Services.GetService(typeof(SpecimenLocated))!;
        located.Save();
    }

    // FR2 row (e): the same call on an unregistered type neither injected nor located is not.
    internal void SaveUnlocated()
    {
        new SpecimenLocated().Save();
    }

    // FR5 (C14): the gate and the write sit in a page method two calls below the handler, so the handler's own text
    // (it names only RelayToTheGuardedWrite, which holds no gate) does not cover it; the IL path does.
    internal void GuardedThroughHelper()
    {
        RelayToTheGuardedWrite();
    }

    private void RelayToTheGuardedWrite()
    {
        GuardedSharedWrite();
    }

    private void GuardedSharedWrite()
    {
        if (!UserState.IsAuthorized("specimen")) return;
        Shared.Save();
    }
}

/// <summary>Stands in for a shared (singleton) service.</summary>
internal sealed class SpecimenShared
{
    public SpecimenModel Current { get; } = new();

    public void Save() { }
}

/// <summary>An unregistered model.</summary>
internal sealed class SpecimenModel
{
    public string? Name { get; set; }
}

/// <summary>An unregistered type the page locates through the service provider.</summary>
internal sealed class SpecimenLocated
{
    public void Save() { }
}

/// <summary>Process-wide state in a static field.</summary>
internal static class SpecimenStatics
{
    public static string? Cache;
}

/// <summary>Stands in for the page's UserState gate (the coverage rule reads its text).</summary>
internal sealed class SpecimenUserState
{
    public bool IsAuthorized(string permission) => permission.Length < 0;
}
