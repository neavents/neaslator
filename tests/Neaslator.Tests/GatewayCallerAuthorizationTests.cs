using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Neaslator;

namespace Neaslator.Tests;

public sealed class GatewayCallerAuthorizationTests
{
    [Fact]
    public void Viewer_CannotWriteMenu_OrUseOnDemandTranslation()
    {
        var tenant = Ulid.NewUlid();
        var venue = Ulid.NewUlid();
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        ctx.Request.Headers["X-Tenant-Id"] = tenant.ToString();
        ctx.Request.Headers["X-Org-Role"] = "viewer";
        ctx.Request.Headers["X-User-Permissions"] = "qrsmartmenu.menu.read";

        var caller = GatewayCaller.From(ctx.Request);
        caller.MaySee(tenant).Should().BeTrue();
        caller.MayWriteMenu(tenant, venue).Should().BeFalse();
        caller.MayUseOnDemandTranslation().Should().BeFalse();
    }

    [Fact]
    public void VenueScopedMember_CanWriteOwnVenue_NotOtherVenue()
    {
        var tenant = Ulid.NewUlid();
        var allowedVenue = Ulid.NewUlid();
        var otherVenue = Ulid.NewUlid();
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        ctx.Request.Headers["X-Tenant-Id"] = tenant.ToString();
        ctx.Request.Headers["X-Org-Role"] = "member";
        ctx.Request.Headers["X-User-Permissions"] = "qrsmartmenu.menu.read,qrsmartmenu.menu.update";
        ctx.Request.Headers["X-Entitlements"] = "qrsmartmenu";
        ctx.Request.Headers["X-Venue-Scope"] = $"venue:{allowedVenue}";

        var caller = GatewayCaller.From(ctx.Request);
        caller.MayWriteMenu(tenant, allowedVenue).Should().BeTrue();
        caller.MayWriteMenu(tenant, otherVenue).Should().BeFalse();
        caller.MayUseOnDemandTranslation().Should().BeTrue();
    }

    [Fact]
    public void OwnerWithoutQrSmartMenuEntitlement_CannotWriteMenu_OrUseOnDemandTranslation()
    {
        var tenant = Ulid.NewUlid();
        var venue = Ulid.NewUlid();
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        ctx.Request.Headers["X-Tenant-Id"] = tenant.ToString();
        ctx.Request.Headers["X-Org-Role"] = "owner";
        ctx.Request.Headers["X-Entitlements"] = "core,bookings";

        var caller = GatewayCaller.From(ctx.Request);
        caller.MayWriteMenu(tenant, venue).Should().BeFalse();
        caller.MayUseOnDemandTranslation().Should().BeFalse();
    }
}
