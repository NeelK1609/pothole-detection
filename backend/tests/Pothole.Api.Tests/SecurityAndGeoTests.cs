using Pothole.Api.Auth;
using Pothole.Api.Services;

namespace Pothole.Api.Tests;

public class ApiKeyTests
{
    [Fact]
    public void Generated_key_round_trips()
    {
        var (key, prefix, hash) = ApiKeys.Generate();

        Assert.True(ApiKeys.TryGetPrefix(key, out var parsed));
        Assert.Equal(prefix, parsed);
        Assert.True(ApiKeys.Matches(key, hash));
        Assert.False(ApiKeys.Matches(key + "x", hash));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("pk_short.secret")]
    [InlineData("pk_devsim01.")]
    [InlineData("xx_devsim01.secret")]
    public void Malformed_keys_are_rejected(string? key) =>
        Assert.False(ApiKeys.TryGetPrefix(key, out _));

    [Fact]
    public void Dev_seed_key_is_well_formed() =>
        Assert.True(ApiKeys.TryGetPrefix("pk_devsim01.local-dev-secret-change-me", out _));
}

public class GeoMathTests
{
    [Fact]
    public void Haversine_matches_known_distance()
    {
        // Winnipeg -> Brandon, ~ 197 km
        var d = GeoMath.HaversineMeters(49.8954, -97.1385, 49.8485, -99.9501);
        Assert.InRange(d, 200_000, 204_000);
    }

    [Fact]
    public void Points_within_merge_radius_share_a_lock_key_even_across_cell_boundary()
    {
        // Two points 6 m apart straddling a 0.01° cell boundary.
        const double boundary = 49.90;
        var a = GeoMath.LockKeysFor(boundary - 3 / 111_320.0, -97.1385, 8);
        var b = GeoMath.LockKeysFor(boundary + 3 / 111_320.0, -97.1385, 8);
        Assert.NotEmpty(a.Intersect(b));
    }

    [Fact]
    public void Lock_keys_are_sorted() =>
        Assert.Equal(GeoMath.LockKeysFor(49.9, -97.0, 8).Order(), GeoMath.LockKeysFor(49.9, -97.0, 8));
}
