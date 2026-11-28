namespace Reeve.Application.Automations;

public interface IAutomationTriggerReloader
{
    void RequestTypeRestartHere(string triggerTypeId);
}
