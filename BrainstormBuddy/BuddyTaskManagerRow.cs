using System.ComponentModel;

namespace BrainstormBuddy;

internal sealed class BuddyTaskManagerRow(string role) : INotifyPropertyChanged
{
    public string AutomationId { get; } = $"TaskManagerRow.{role}";
    public string ActivityAutomationId { get; } = $"TaskManagerActivity.{role}";
    public string CpuAutomationId { get; } = $"TaskManagerCpu.{role}";
    public string WorkingSetAutomationId { get; } = $"TaskManagerWorkingSet.{role}";
    public string GpuAutomationId { get; } = $"TaskManagerGpu.{role}";
    private string _name = "";
    private string _activity = "";
    private string _cpu = "";
    private string _workingSet = "";
    private string _gpu = "";
    private string _gpuToolTip = "";

    public string Name => _name;
    public string Activity => _activity;
    public string Cpu => _cpu;
    public string WorkingSet => _workingSet;
    public string Gpu => _gpu;
    public string GpuToolTip => _gpuToolTip;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(string name, string activity, string cpu, string workingSet, string gpu, string? gpuToolTip = null)
    {
        Set(ref _name, name, nameof(Name));
        Set(ref _activity, activity, nameof(Activity));
        Set(ref _cpu, cpu, nameof(Cpu));
        Set(ref _workingSet, workingSet, nameof(WorkingSet));
        Set(ref _gpu, gpu, nameof(Gpu));
        Set(ref _gpuToolTip, gpuToolTip ?? gpu, nameof(GpuToolTip));
    }

    private void Set(ref string field, string value, string property)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}
