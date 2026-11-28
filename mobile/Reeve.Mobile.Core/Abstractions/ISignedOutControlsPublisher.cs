namespace Reeve.Mobile.Core.Abstractions;

public interface ISignedOutControlsPublisher
{
    Task PublishSignedOutAsync();

    Task PublishSignedInAsync();
}
