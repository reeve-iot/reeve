using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiAppVersionProvider : IAppVersionProvider
{
    public string DisplayVersion => AppInfo.Current.VersionString;

    public string BuildNumber => AppInfo.Current.BuildString;
}
