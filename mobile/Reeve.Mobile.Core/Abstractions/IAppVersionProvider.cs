namespace Reeve.Mobile.Core.Abstractions;

public interface IAppVersionProvider
{
    string DisplayVersion { get; }

    string BuildNumber { get; }
}
