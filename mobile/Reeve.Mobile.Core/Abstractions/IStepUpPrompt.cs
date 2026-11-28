namespace Reeve.Mobile.Core.Abstractions;

public interface IStepUpPrompt
{
    Task<string?> ConfirmAsync(Services.StepUpPurpose purpose, CancellationToken cancellationToken = default);
}
