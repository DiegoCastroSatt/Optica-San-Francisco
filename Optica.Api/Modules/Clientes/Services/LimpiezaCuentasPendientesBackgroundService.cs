namespace Optica.Api.Modules.Clientes.Services;

// Ejecuta la limpieza de cuentas sin confirmar al iniciar la API y luego una vez al día.
public sealed class LimpiezaCuentasPendientesBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<LimpiezaCuentasPendientesBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Intervalo = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var temporizador = new PeriodicTimer(Intervalo);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var servicio = scope.ServiceProvider.GetRequiredService<LimpiezaCuentasPendientesService>();
                await servicio.LimpiarAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError("Falló la limpieza de cuentas de cliente sin confirmar ({TipoError}).", ex.GetType().Name);
            }
        }
        while (await temporizador.WaitForNextTickAsync(stoppingToken));
    }
}
