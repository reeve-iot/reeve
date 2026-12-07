namespace Reeve.PluginDeployment;

public static class DeploymentSchemas
{
    private const string DeploymentResource = "Reeve.PluginDeployment.deployment.schema.json";

    public static string Deployment => Read(DeploymentResource);

    private static string Read(string resourceName)
    {
        using var stream = typeof(DeploymentSchemas).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The embedded schema '{resourceName}' is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
