using System.Windows;
using GameFixer.Fixing;

namespace GameFixer.UI;

/// <summary>What one game card shows. Rebuilt on every refresh, so no change notification.</summary>
public sealed class GameRow
{
    public required GameInfo Game { get; init; }
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public string? LastProblem { get; init; }
    public bool Enabled { get; init; }
    public bool CanStronger { get; init; }
    public bool CanGentler { get; init; }

    public Visibility LastProblemVisibility => LastProblem != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SaveLogsVisibility => LastProblemVisibility;
    public Visibility StrongerVisibility => CanStronger ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GentlerVisibility => CanGentler ? Visibility.Visible : Visibility.Collapsed;
}
