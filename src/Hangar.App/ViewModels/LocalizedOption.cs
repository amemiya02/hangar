namespace Hangar.App.ViewModels;

public sealed record LocalizedOption(string Value, string Label)
{
    public override string ToString() => Label;
}
