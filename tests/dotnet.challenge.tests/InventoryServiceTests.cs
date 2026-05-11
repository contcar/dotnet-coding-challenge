using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.tests;

public class InventoryServiceTests
{
    private static InventoryService NewService() => new(
        new SimpleObjectCache<Guid, Product>(),
        new SimpleObjectCache<Guid, Reservation>());

    [Fact]
    public async Task Confirm_ActiveReservation_ReturnsSuccess()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 2, 60);

        var result = await svc.ConfirmAsync(reservation!.Id);

        result.Should().Be(ConfirmResult.Success);
        var r = await svc.GetReservationAsync(reservation.Id);
        r!.Status.Should().Be(ReservationStatus.Confirmed);
    }

    [Fact]
    public async Task Confirm_AlreadyConfirmed_IsIdempotent()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 1, 60);
        await svc.ConfirmAsync(reservation!.Id);

        var result = await svc.ConfirmAsync(reservation.Id);

        result.Should().Be(ConfirmResult.AlreadyConfirmed);
    }

    [Fact]
    public async Task Confirm_UnknownId_ReturnsNotFound()
    {
        var svc = NewService();
        var result = await svc.ConfirmAsync(Guid.NewGuid());
        result.Should().Be(ConfirmResult.NotFound);
    }

    [Fact]
    public async Task Confirm_ReleasedReservation_ReturnsIllegalState()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 1, 60);
        await svc.ReleaseAsync(reservation!.Id);

        var result = await svc.ConfirmAsync(reservation.Id);

        result.Should().Be(ConfirmResult.IllegalState);
    }

    [Fact]
    public async Task Confirm_ExpiredReservation_ReturnsIllegalState()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 1, ttlSeconds: -1); // already expired

        var result = await svc.ConfirmAsync(reservation!.Id);

        result.Should().Be(ConfirmResult.IllegalState);
    }

    [Fact]
    public async Task Release_ActiveReservation_RestoresStock()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 3, 60);

        var result = await svc.ReleaseAsync(reservation!.Id);

        result.Should().Be(ReleaseResult.Success);
        var reloaded = await svc.GetProductAsync(product.Id);
        reloaded!.Stock.Should().Be(5);
    }

    [Fact]
    public async Task Release_ConfirmedReservation_RestoresStock()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 2, 60);
        await svc.ConfirmAsync(reservation!.Id);

        var result = await svc.ReleaseAsync(reservation.Id);

        result.Should().Be(ReleaseResult.Success);
        var reloaded = await svc.GetProductAsync(product.Id);
        reloaded!.Stock.Should().Be(5);
    }

    [Fact]
    public async Task Release_AlreadyReleased_IsIdempotent()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 1, 60);
        await svc.ReleaseAsync(reservation!.Id);

        var result = await svc.ReleaseAsync(reservation.Id);

        result.Should().Be(ReleaseResult.AlreadyReleased);
        // Stock must not be double-incremented
        var reloaded = await svc.GetProductAsync(product.Id);
        reloaded!.Stock.Should().Be(5);
    }

    [Fact]
    public async Task Release_UnknownId_ReturnsNotFound()
    {
        var svc = NewService();
        var result = await svc.ReleaseAsync(Guid.NewGuid());
        result.Should().Be(ReleaseResult.NotFound);
    }

    [Fact]
    public async Task SweepExpired_ExpiredActiveReservation_MarksExpiredAndRestoresStock()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 2, ttlSeconds: -1);

        await svc.SweepExpiredAsync();

        var r = await svc.GetReservationAsync(reservation!.Id);
        r!.Status.Should().Be(ReservationStatus.Expired);

        var p = await svc.GetProductAsync(product.Id);
        p!.Stock.Should().Be(5);
    }

    [Fact]
    public async Task SweepExpired_ActiveNotExpired_IsNotTouched()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 2, ttlSeconds: 3600);

        await svc.SweepExpiredAsync();

        var r = await svc.GetReservationAsync(reservation!.Id);
        r!.Status.Should().Be(ReservationStatus.Active);

        var p = await svc.GetProductAsync(product.Id);
        p!.Stock.Should().Be(3); // stock still decremented
    }

    [Fact]
    public async Task GetReservation_ExpiredActive_LazilyExpiresAndRestoresStock()
    {
        // Get must return the correct state even before the background sweeper runs.
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 2, ttlSeconds: -1); // already expired

        var r = await svc.GetReservationAsync(reservation!.Id);

        r!.Status.Should().Be(ReservationStatus.Expired);
        var p = await svc.GetProductAsync(product.Id);
        p!.Stock.Should().Be(5);
    }

    [Fact]
    public async Task GetReservation_ExpiredActiveReadTwice_StockRestoredExactlyOnce()
    {
        // Idempotency of lazy expiry: stock must not be double-incremented.
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 2, ttlSeconds: -1);

        await svc.GetReservationAsync(reservation!.Id);
        await svc.GetReservationAsync(reservation.Id);

        var p = await svc.GetProductAsync(product.Id);
        p!.Stock.Should().Be(5);
    }
}
