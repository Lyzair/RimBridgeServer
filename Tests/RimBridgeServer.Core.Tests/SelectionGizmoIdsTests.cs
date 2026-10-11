using RimBridgeServer.Core;
using Xunit;

namespace RimBridgeServer.Core.Tests;

public class SelectionGizmoIdsTests
{
    [Fact]
    public void CreateSelectionFingerprint_IsDeterministic()
    {
        var first = SelectionGizmoIds.CreateSelectionFingerprint(["thing:Thing_1", "zone:Zone_2"]);
        var second = SelectionGizmoIds.CreateSelectionFingerprint(["thing:Thing_1", "zone:Zone_2"]);

        Assert.Equal(first, second);
    }

    [Fact]
    public void CreateSelectionFingerprint_DiffersWhenOrderChanges()
    {
        var first = SelectionGizmoIds.CreateSelectionFingerprint(["thing:Thing_1", "zone:Zone_2"]);
        var second = SelectionGizmoIds.CreateSelectionFingerprint(["zone:Zone_2", "thing:Thing_1"]);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void CreateGizmoId_EmbedsSelectionFingerprint()
    {
        var selectionFingerprint = SelectionGizmoIds.CreateSelectionFingerprint(["thing:Thing_1"]);
        var gizmoId = SelectionGizmoIds.CreateGizmoId(selectionFingerprint, 3, ["Command_Action", "Draft"]);

        Assert.True(SelectionGizmoIds.TryReadSelectionFingerprint(gizmoId, out var parsed));
        Assert.Equal(selectionFingerprint, parsed);
    }

    [Fact]
    public void TryReadGizmoId_ParsesFingerprintOrdinalAndHash()
    {
        var selectionFingerprint = SelectionGizmoIds.CreateSelectionFingerprint(["thing:Thing_1"]);
        var gizmoId = SelectionGizmoIds.CreateGizmoId(selectionFingerprint, 9, ["Command_Toggle", "Draft"]);

        Assert.True(SelectionGizmoIds.TryReadGizmoId(gizmoId, out var parsedFingerprint, out var ordinal, out var signatureHash));
        Assert.Equal(selectionFingerprint, parsedFingerprint);
        Assert.Equal(9, ordinal);
        Assert.NotEmpty(signatureHash);
    }

    [Fact]
    public void TryReadGizmoId_RejectsForeignIds()
    {
        Assert.False(SelectionGizmoIds.TryReadGizmoId("ui-element:1:2:3", out _, out _, out _));
        Assert.False(SelectionGizmoIds.TryReadGizmoId("selection-gizmo:sel-x", out _, out _, out _));
        Assert.False(SelectionGizmoIds.TryReadGizmoId("selection-gizmo:sel-x:0:deadbeef", out _, out _, out _));
        Assert.False(SelectionGizmoIds.TryReadGizmoId("selection-gizmo:sel-x:notanumber:deadbeef", out _, out _, out _));
        Assert.False(SelectionGizmoIds.TryReadGizmoId("", out _, out _, out _));
        Assert.False(SelectionGizmoIds.TryReadGizmoId(null, out _, out _, out _));
    }

    [Fact]
    public void TryReadGizmoId_SameSignaturePartsYieldSameHash()
    {
        var selectionFingerprint = SelectionGizmoIds.CreateSelectionFingerprint(["thing:Thing_1"]);
        var first = SelectionGizmoIds.CreateGizmoId(selectionFingerprint, 9, ["Command_Toggle", "Draft"]);
        var second = SelectionGizmoIds.CreateGizmoId(selectionFingerprint, 9, ["Command_Toggle", "Draft"]);

        Assert.True(SelectionGizmoIds.TryReadGizmoId(first, out _, out _, out var firstHash));
        Assert.True(SelectionGizmoIds.TryReadGizmoId(second, out _, out _, out var secondHash));
        Assert.Equal(firstHash, secondHash);
    }

    [Fact]
    public void TryReadGizmoId_DifferentSignaturePartsYieldDifferentHash()
    {
        var selectionFingerprint = SelectionGizmoIds.CreateSelectionFingerprint(["thing:Thing_1"]);
        var draft = SelectionGizmoIds.CreateGizmoId(selectionFingerprint, 9, ["Command_Toggle", "Draft"]);
        var autoSelection = SelectionGizmoIds.CreateGizmoId(selectionFingerprint, 9, ["Command_Toggle", "Auto Selection"]);

        Assert.True(SelectionGizmoIds.TryReadGizmoId(draft, out _, out _, out var draftHash));
        Assert.True(SelectionGizmoIds.TryReadGizmoId(autoSelection, out _, out _, out var autoSelectionHash));
        Assert.NotEqual(draftHash, autoSelectionHash);
    }
}
