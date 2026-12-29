namespace Pulot.Services;

public interface IWindowService
{
    void Minimize();
    void ToggleMaximize();
    void Close();

    /// <summary>Yes/No question that defaults to No.</summary>
    bool Confirm(string title, string message);
}
