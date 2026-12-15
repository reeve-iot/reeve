using Reeve.Contracts.Applications;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class ApplicationsArea : ContractArea
{
    public override string Name => "applications";

    public override void Define(AreaBuilder area)
    {
        area.Response<ApplicationTypeDto>()
            .Response<ApplicationDto>()
            .Response<ApplicationWorkloadDto>()
            .Response<ApplicationPreviewResponse>()
            .Request<ApplicationPreviewRequest>()
            .Request<ApplicationDeployRequest>()
            .Response<ApplicationUpdatePreviewResponse>()
            .Request<ApplicationUpdatePreviewRequest>()
            .Request<ApplicationUpdateRequest>()
            .Request<ApplicationEnabledRequest>()
            .Response<PluginPoolsUpdatePreviewResponse>()
            .Response<PluginPoolUpdatePreview>()
            .Request<PluginPoolsUpdateRequest>()
            .Request<PluginPoolUpdateConsent>()
            .Response<PluginPoolsUpdateStartedResponse>();
    }
}
