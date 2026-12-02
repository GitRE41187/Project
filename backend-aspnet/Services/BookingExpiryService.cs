using Microsoft.AspNetCore.SignalR;
using Npgsql;
using backend_aspnet.Hubs;

namespace backend_aspnet.Services;

/// <summary>
/// Keeps booking status in step with the clock and takes a robot back once the user
/// holding it no longer has a booking that covers the current time (the booking ended
/// or was cancelled): stops whatever is running on the robot, releases it and tells
/// every browser. Runs on a timer; <see cref="SweepAsync"/> can also be called directly
/// when a booking is cancelled so the robot is freed at once.
/// </summary>
public sealed class BookingExpiryService : BackgroundService
{
    private readonly DatabaseService _db;
    private readonly AppTimeService _clock;
    private readonly RobotConnectionService _robots;
    private readonly RobotCommandBrokerService _broker;
    private readonly IHubContext<RobotHub> _hub;
    private readonly ILogger<BookingExpiryService> _logger;
    private readonly TimeSpan _interval;
    private readonly SemaphoreSlim _sweepLock = new(1, 1);

    public BookingExpiryService(
        DatabaseService db,
        AppTimeService clock,
        RobotConnectionService robots,
        RobotCommandBrokerService broker,
        IHubContext<RobotHub> hub,
        IConfiguration config,
        ILogger<BookingExpiryService> logger)
    {
        _db = db;
        _clock = clock;
        _robots = robots;
        _broker = broker;
        _hub = hub;
        _logger = logger;
        _interval = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Booking:ExpirySweepSeconds", 30), 5, 600));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            do
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Booking expiry sweep failed; will retry on the next tick");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // host is shutting down
        }
    }

    /// <summary>Syncs booking status, then releases every robot whose holder has no current booking.</summary>
    /// <returns>How many robots were released.</returns>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        await _sweepLock.WaitAsync(cancellationToken);
        try
        {
            var now = _clock.NowInRegionDb();
            var orphaned = new List<(string CarId, int UserId)>();

            await using (var conn = await _db.GetConnectionAsync())
            {
                await using (var activate = new NpgsqlCommand(
                    "UPDATE BOOKINGS SET status = 'active' WHERE status = 'pending' AND start_time <= @now AND end_time > @now", conn))
                {
                    activate.Parameters.AddWithValue("@now", now);
                    await activate.ExecuteNonQueryAsync(cancellationToken);
                }

                // 'pending' is included so a slot nobody opened while it was live does not stay in the queue forever.
                await using (var done = new NpgsqlCommand(
                    "UPDATE BOOKINGS SET status = 'done' WHERE status IN ('pending', 'active') AND end_time <= @now", conn))
                {
                    done.Parameters.AddWithValue("@now", now);
                    await done.ExecuteNonQueryAsync(cancellationToken);
                }

                await using var find = new NpgsqlCommand(
                    """
                    SELECT rc.car_id, rc.current_user_id
                    FROM ROBOT_CARS rc
                    WHERE rc.current_user_id IS NOT NULL
                      AND NOT EXISTS (
                        SELECT 1 FROM BOOKINGS b
                        WHERE b.user_id = rc.current_user_id
                          AND b.status IN ('pending', 'active')
                          AND b.start_time <= @now
                          AND b.end_time > @now)
                    """, conn);
                find.Parameters.AddWithValue("@now", now);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    orphaned.Add((reader.GetString(0), reader.GetInt32(1)));
            }

            foreach (var (carId, userId) in orphaned)
                await StopAndReleaseAsync(carId, userId, cancellationToken);

            return orphaned.Count;
        }
        finally
        {
            _sweepLock.Release();
        }
    }

    private async Task StopAndReleaseAsync(string carId, int userId, CancellationToken cancellationToken)
    {
        var robot = _robots.GetRobot(carId);
        var name = robot?.Name ?? carId;

        if (robot != null && !string.IsNullOrEmpty(robot.ConnectionId))
        {
            // Camera first: the Pi only lets its current user stop the camera, and "stop" clears that user.
            foreach (var command in new[] { "camera_stop", "stop" })
            {
                var result = await _broker.SendCommandAsync(carId, command, new { user_id = userId }, TimeSpan.FromSeconds(10), cancellationToken);
                // 403/404 just mean the camera was off or nothing was running.
                if (!result.Success && result.StatusCode >= 500)
                    _logger.LogWarning("Auto-release: {Command} on {CarId} failed: {Error}", command, carId, result.Error);
            }
        }

        var released = await _robots.ForceReleaseAsync(carId);
        var connected = released != null && !string.IsNullOrEmpty(released.ConnectionId);

        try
        {
            await using var conn = await _db.GetConnectionAsync();
            await using var log = new NpgsqlCommand(
                """
                INSERT INTO EXECUTION_LOGS (user_id, booking_id, action, details)
                VALUES (@uid,
                        (SELECT id FROM BOOKINGS WHERE user_id = @uid AND status IN ('done', 'cancelled')
                         ORDER BY updated_at DESC LIMIT 1),
                        'stop', @d)
                """, conn);
            log.Parameters.AddWithValue("@uid", userId);
            log.Parameters.AddWithValue("@d", $"Booking ended; {name} stopped and released automatically");
            await log.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Auto-release: could not write execution log for user {UserId}", userId);
        }

        await _hub.Clients.All.SendAsync("RobotStatusUpdate", new
        {
            carId,
            status = connected ? "available" : "disconnected",
            userId = (int?)null,
            reason = "booking_ended",
            timestamp = DateTime.UtcNow.ToString("o")
        }, cancellationToken);

        _logger.LogInformation("Auto-released robot {CarId} from user {UserId}: no current booking", carId, userId);
    }
}
