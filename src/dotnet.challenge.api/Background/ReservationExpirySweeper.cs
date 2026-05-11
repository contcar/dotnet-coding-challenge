using dotnet.challenge.api.Services;

namespace dotnet.challenge.api.Background;

/// <summary>
/// Periodically sweeps Active reservations whose ExpiresAt has passed and returns
/// their quantity to the owning product's Stock.
/// </summary>
public class ReservationExpirySweeper : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<ReservationExpirySweeper> _logger;

    public ReservationExpirySweeper(IServiceProvider services, ILogger<ReservationExpirySweeper> logger)
    {
        _services = services;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(() => LoopAsync(cancellationToken), cancellationToken);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                using var scope = _services.CreateScope();
                var inventory = scope.ServiceProvider.GetRequiredService<IInventoryService>();
                await inventory.SweepExpiredAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Expiry sweep failed");
            }
        }
    }
}
