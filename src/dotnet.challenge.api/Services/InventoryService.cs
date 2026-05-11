using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.api.Services;

public class InventoryService : IInventoryService
{
    private readonly ISimpleObjectCache<Guid, Product> _products;
    private readonly ISimpleObjectCache<Guid, Reservation> _reservations;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public InventoryService(
        ISimpleObjectCache<Guid, Product> products,
        ISimpleObjectCache<Guid, Reservation> reservations)
    {
        _products = products;
        _reservations = reservations;
    }

    public async Task<Product> CreateProductAsync(string name, int stock)
    {
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = name,
            Stock = stock
        };
        await _products.AddAsync(product.Id, product);
        return product;
    }

    public Task<Product?> GetProductAsync(Guid id) => _products.GetAsync(id);

    /// <summary>
    /// The stock check (product.Stock < quantity) and the stock decrement were two separate operations with no mutual exclusion between them.
    /// Two threads could both read stock = 1, both pass the guard, and both decrement, resulting in stock = -1 (overselling). 
    /// Fixed by wrapping the entire check-and-decrement (and all other stock-mutating operations) inside a SemaphoreSlim(1,1).
    /// </summary>
    public async Task<(ReserveResult Result, Reservation? Reservation)> TryReserveAsync(
        Guid productId, int quantity, int ttlSeconds)
    {
        await _lock.WaitAsync();
        try
        {
            var product = await _products.GetAsync(productId);
            if (product is null)
                return (ReserveResult.ProductNotFound, null);

            if (product.Stock < quantity)
                return (ReserveResult.InsufficientStock, null);

            product.Stock -= quantity;
            await _products.UpdateAsync(productId, product);

            var now = DateTime.UtcNow;
            var reservation = new Reservation
            {
                Id = Guid.NewGuid(),
                ProductId = productId,
                Quantity = quantity,
                CreatedAt = now,
                ExpiresAt = now.AddSeconds(ttlSeconds),
                Status = ReservationStatus.Active
            };
            await _reservations.AddAsync(reservation.Id, reservation);

            return (ReserveResult.Success, reservation);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<Reservation?> GetReservationAsync(Guid id)
    {
        var reservation = await _reservations.GetAsync(id);
        if (reservation is null || reservation.Status != ReservationStatus.Active || !IsExpired(reservation))
            return reservation;

        // Lazily expire on read so the caller always sees the correct state,
        // even if the background sweeper hasn't run yet.
        await _lock.WaitAsync();
        try
        {
            var current = await _reservations.GetAsync(id);
            await TryExpireReservationAsync(current);
            return current;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<ConfirmResult> ConfirmAsync(Guid reservationId)
    {
        await _lock.WaitAsync();
        try
        {
            var reservation = await _reservations.GetAsync(reservationId);
            if (reservation is null)
                return ConfirmResult.NotFound;

            if (reservation.Status == ReservationStatus.Confirmed)
                return ConfirmResult.AlreadyConfirmed;

            if (reservation.Status != ReservationStatus.Active || IsExpired(reservation))
                return ConfirmResult.IllegalState;

            reservation.Status = ReservationStatus.Confirmed;
            await _reservations.UpdateAsync(reservationId, reservation);
            return ConfirmResult.Success;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<ReleaseResult> ReleaseAsync(Guid reservationId)
    {
        await _lock.WaitAsync();
        try
        {
            var reservation = await _reservations.GetAsync(reservationId);
            if (reservation is null)
                return ReleaseResult.NotFound;

            if (reservation.Status == ReservationStatus.Released || reservation.Status == ReservationStatus.Expired)
                return ReleaseResult.AlreadyReleased;

            reservation.Status = ReservationStatus.Released;
            await _reservations.UpdateAsync(reservationId, reservation);

            var product = await _products.GetAsync(reservation.ProductId);
            if (product is not null)
            {
                product.Stock += reservation.Quantity;
                await _products.UpdateAsync(product.Id, product);
            }

            return ReleaseResult.Success;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SweepExpiredAsync()
    {
        var reservations = await _reservations.GetAllAsync();
        var expired = reservations
            .Where(r => r.Status == ReservationStatus.Active && IsExpired(r))
            .ToList();

        if (expired.Count == 0)
            return;

        await _lock.WaitAsync();
        try
        {
            foreach (var reservation in expired)
            {
                // Re-check under lock in case state changed
                var current = await _reservations.GetAsync(reservation.Id);
                await TryExpireReservationAsync(current);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Marks a reservation as Expired and restores its stock to the owning product.
    /// Must be called with <see cref="_lock"/> already held.
    /// No-ops if the reservation is null, not Active, or not yet expired.
    /// </summary>
    private async Task TryExpireReservationAsync(Reservation? reservation)
    {
        if (reservation is null || reservation.Status != ReservationStatus.Active || !IsExpired(reservation))
            return;

        reservation.Status = ReservationStatus.Expired;
        await _reservations.UpdateAsync(reservation.Id, reservation);

        var product = await _products.GetAsync(reservation.ProductId);
        if (product is not null)
        {
            product.Stock += reservation.Quantity;
            await _products.UpdateAsync(product.Id, product);
        }
    }

    /// <summary>
    /// True if the reservation's expiry has passed.
    /// All timestamps (CreatedAt, ExpiresAt) are assigned as DateTime.UtcNow, but IsExpired compared against DateTime.Now (local time). 
    /// On hosts where the timezone is not UTC this produces incorrect expiry decisions. 
    /// Fixed by changing the comparison to DateTime.UtcNow.
    /// </summary>
    public static bool IsExpired(Reservation reservation)
    {
        return reservation.ExpiresAt < DateTime.UtcNow;
    }
}
