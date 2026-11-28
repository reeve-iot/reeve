using Reeve.Contracts;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class BlueprintsArea : ContractArea
{
    public override string Name => "blueprints";

    public override void Define(AreaBuilder area)
    {
        area.Response<BlueprintRepositoryDto>()
            .Response<BlueprintSummaryDto>()
            .Response<BlueprintDetailsDto>()
            .Response<BlueprintInstallationDto>()
            .Response<BindingErrorDto>()
            .Response<UpdateBlueprintResult>()
            .Response<UpdateAvailableDto>()
            .Response<InstallBlueprintResponse>()
            .Response<BlueprintRollbackResponse>()
            .Request<AddBlueprintRepositoryRequest>()
            .Request<UpdateBlueprintRepositoryRequest>()
            .Request<InstallBlueprintWithInputsRequest>()
            .Request<RepairInstallationRequest>()
            .Request<BlueprintRollbackRequest>();

        area.Response<BlueprintMarketplaceListDto>()
            .Response<BlueprintMarketplaceDetailDto>()
            .Response<BlueprintVersionDto>()
            .Response<InstalledBlueprintDto>()
            .Response<BlueprintUninstallResponse>();
    }
}
