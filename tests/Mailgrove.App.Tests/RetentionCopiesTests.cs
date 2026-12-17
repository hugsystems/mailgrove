using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>RV2-D D-04 / D-06: the delete confirmation names the copies; permanent delete needs two; the minimum is one day.</summary>
public class RetentionCopiesTests
{
    private static StorageItem Item(string id, StorageKind kind, bool required, bool enabled = true) =>
        new(new StorageTarget { Id = id, DisplayName = id, Kind = kind, Path = @"\\nas\" + id, Required = required, Enabled = enabled });

    [Fact]
    public void OneLocalRequiredLocation_IsOneCopy_OnlyOnThisPc_AndPermanentIsNotAllowed()
    {
        var copies = RetentionEditor.SummarizeCopies([Item("main", StorageKind.LocalFolder, true), Item("spare", StorageKind.SmbShare, false)]);

        Assert.Equal(1, copies.RequiredCount);
        Assert.True(copies.OnlyLocal);
        Assert.True(copies.NeedsWarning);
        Assert.False(copies.PermanentAllowed);
        Assert.Contains("1 required storage location.", RetentionEditor.CopyText(copies));
        Assert.Contains("After deleting, the only copy of these emails is on this PC.", RetentionEditor.CopyText(copies));
    }

    [Fact]
    public void TwoLocalFolders_AreTwoCopies_ButStillOnlyOnThisPc_SoTheWarningStays()
    {
        var copies = RetentionEditor.SummarizeCopies([Item("a", StorageKind.LocalFolder, true), Item("b", StorageKind.LocalFolder, true)]);

        Assert.Equal(2, copies.RequiredCount);
        Assert.True(copies.PermanentAllowed);
        Assert.True(copies.NeedsWarning);
        Assert.Contains("2 required storage locations.", RetentionEditor.CopyText(copies));
    }

    [Fact]
    public void LocalPlusNetworkShare_IsTwoCopies_NoWarning()
    {
        var copies = RetentionEditor.SummarizeCopies([Item("a", StorageKind.LocalFolder, true), Item("nas", StorageKind.SmbShare, true)]);

        Assert.False(copies.OnlyLocal);
        Assert.False(copies.NeedsWarning);
        Assert.True(copies.PermanentAllowed);
        Assert.DoesNotContain("only copy", RetentionEditor.CopyText(copies));
    }

    [Fact]
    public void DisabledAndOptionalLocations_DoNotCount()
    {
        var copies = RetentionEditor.SummarizeCopies([
            Item("a", StorageKind.SmbShare, true), Item("off", StorageKind.SmbShare, true, enabled: false), Item("optional", StorageKind.SmbShare, false)]);

        Assert.Equal(1, copies.RequiredCount);
        Assert.False(copies.PermanentAllowed);
        Assert.True(copies.NeedsWarning);                       // one copy: the warning applies even though it is not on this PC
    }

    [Fact]
    public void NoRequiredLocation_IsZeroCopies_AndWarns()
    {
        var copies = RetentionEditor.SummarizeCopies([]);

        Assert.Equal(0, copies.RequiredCount);
        Assert.True(copies.NeedsWarning);
        Assert.False(copies.PermanentAllowed);
    }

    [Fact]
    public void PermanentDelete_IsOffered_OnlyWithTwoRequiredLocations_AndTheReasonIsShownOtherwise()
    {
        var editor = new RetentionEditor();
        Assert.True(editor.PermanentAllowed);                      // nothing known yet: no block

        editor.SetCopies(RetentionEditor.SummarizeCopies([Item("main", StorageKind.LocalFolder, true), Item("spare", StorageKind.SmbShare, false)]));
        Assert.False(editor.PermanentAllowed);
        Assert.True(editor.HasPermanentBlocked);
        Assert.Contains("two required", editor.PermanentBlockedText);
        Assert.Contains("1", editor.PermanentBlockedText);

        editor.SetCopies(RetentionEditor.SummarizeCopies([Item("a", StorageKind.LocalFolder, true), Item("b", StorageKind.SmbShare, true)]));
        Assert.True(editor.PermanentAllowed);
        Assert.False(editor.HasPermanentBlocked);
        Assert.Equal("", editor.PermanentBlockedText);
    }

    [Fact]
    public void DaysUntilDeletion_HasAMinimumOfOneDay()
    {
        var account = new AccountItem(new AccountSettings { Id = "a", DisplayName = "a", Kind = SourceKind.Imap });
        var editor = new RetentionEditor();
        editor.SetSelection([account]);

        editor.DeleteOlderThanDays = 0;
        Assert.Equal(1, account.DeleteOlderThanDays);

        editor.DeleteOlderThanDays = -5;
        Assert.Equal(1, account.DeleteOlderThanDays);

        editor.DeleteOlderThanDays = 90;
        Assert.Equal(90, account.DeleteOlderThanDays);
    }
}
