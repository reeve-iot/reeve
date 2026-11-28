namespace ReeveWorkflow.Core.Model
{
    public sealed class WorkflowLibraryUnauthorizedAccessException(string message) : UnauthorizedAccessException(message);
}

namespace ReeveWorkflowKit.Vendor
{
    public sealed class LookalikeUnauthorizedAccessException(string message) : UnauthorizedAccessException(message);
}

namespace Contoso.Reeve.Plugin
{
    public sealed class ThirdPartyUnauthorizedAccessException(string message) : UnauthorizedAccessException(message);
}
