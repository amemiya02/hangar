namespace Hangar.App.ViewModels;

public interface ITokenStore
{
    bool Contains(string targetName);

    void Store(string targetName, string token);

    void Delete(string targetName);
}
