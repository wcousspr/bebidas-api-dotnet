namespace crudEbancoDist8.Options;

public sealed record MaintenanceMode(bool Enabled)
{
    public static MaintenanceMode FromConfiguration(IConfiguration configuration, string? environmentValue = null)
    {
        bool? environmentEnabled = null;
        if (environmentValue is not null)
        {
            if (!bool.TryParse(environmentValue, out var parsed))
                throw new InvalidOperationException("A variável Maintenance__Enabled deve ser true ou false.");
            environmentEnabled = parsed;
        }

        var setting = configuration.GetSection("Maintenance").GetChildren()
            .FirstOrDefault(child => child.Key.Equals("Enabled", StringComparison.OrdinalIgnoreCase));
        if (setting is null)
            return new MaintenanceMode(environmentEnabled ?? false);

        if (!bool.TryParse(setting.Value, out var enabled) || setting.GetChildren().Any())
            throw new InvalidOperationException("Maintenance:Enabled deve ser true ou false.");

        if (environmentEnabled is not null && environmentEnabled.Value != enabled)
            throw new InvalidOperationException("Conflito entre Maintenance__Enabled e a configuração efetiva de manutenção.");

        return new MaintenanceMode(enabled);
    }
}
