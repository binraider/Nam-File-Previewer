namespace NamFilePreviewer.Models;

public sealed class NamListItem
{
    public required string FullPath { get; init; }
    public required string DisplayName { get; init; }

    public override string ToString() => DisplayName;
}
