using System.ComponentModel;

namespace BrainstormBuddy.Config;

public class AgentConfig : INotifyPropertyChanged
{
    public string Id { get; set; } = "";
    private string _name = "";
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Color { get; set; } = "#4ADE80";
    public string Icon { get; set; } = "";
    public string SystemPrompt { get; set; } = "";
    public string WhenToAnswer { get; set; } = "";
    public string Model { get; set; } = "";
    internal AgentConfig Snapshot()
    {
        var snapshot = (AgentConfig)MemberwiseClone();
        snapshot.PropertyChanged = null;
        return snapshot;
    }
    public int MaxWords { get; set; } = 120;
    public string Tone { get; set; } = "Деловой";
    public string Style { get; set; } = "Структурированный";
    public string Language { get; set; } = "ru";
    public string ExtraInstructions { get; set; } = "";
    public bool Enabled { get; set; } = true;
}