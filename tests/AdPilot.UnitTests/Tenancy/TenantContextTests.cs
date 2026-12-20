using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Xunit;

namespace AdPilot.UnitTests.Tenancy;

/// <summary>T3 task 2.2: ambient scope semantics (design §1).</summary>
public sealed class TenantContextTests
{
    private static readonly Guid OrgA = Guid.NewGuid();
    private static readonly Guid OrgB = Guid.NewGuid();
    private static readonly Guid User = Guid.NewGuid();

    [Fact]
    public void Empty_context_fails_closed()
    {
        var tenant = new AmbientTenantContext();
        Assert.Null(tenant.OrganizationId);
        Assert.False(tenant.HasTenant);
        Assert.Throws<TenantContextMissingException>(
            () => tenant.RequireOrganizationId());
    }

    [Fact]
    public void Nesting_and_disposal_restore_previous()
    {
        var tenant = new AmbientTenantContext();
        using (tenant.BeginOrganization(OrgA, User, Role.Owner))
        {
            Assert.Equal(OrgA, tenant.OrganizationId);
            using (tenant.BeginOrganization(OrgB))
            {
                Assert.Equal(OrgB, tenant.OrganizationId);
            }

            Assert.Equal(OrgA, tenant.OrganizationId);
            Assert.Equal(Role.Owner, tenant.Role);
        }

        // Outermost dispose clears (pack acceptance 5).
        Assert.Null(tenant.OrganizationId);
        Assert.Null(tenant.UserId);
    }

    [Fact]
    public void BeginUser_has_no_tenant()
    {
        var tenant = new AmbientTenantContext();
        using (tenant.BeginUser(User))
        {
            Assert.Equal(User, tenant.UserId);
            Assert.False(tenant.HasTenant);
            Assert.Throws<TenantContextMissingException>(
                () => tenant.RequireOrganizationId());
        }
    }

    [Fact]
    public async Task Scope_flows_into_awaited_children()
    {
        var tenant = new AmbientTenantContext();
        using (tenant.BeginOrganization(OrgA))
        {
            var seen = await Task.Run(async () =>
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                return tenant.OrganizationId;
            });
            Assert.Equal(OrgA, seen);
        }
    }

    [Fact]
    public async Task Parallel_branches_with_different_orgs_do_not_bleed()
    {
        var tenant = new AmbientTenantContext();

        async Task<Guid?> Branch(Guid org)
        {
            using var scope = tenant.BeginOrganization(org);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            return tenant.OrganizationId;
        }

        var results = await Task.WhenAll(
            Task.Run(() => Branch(OrgA)), Task.Run(() => Branch(OrgB)));
        Assert.Equal(OrgA, results[0]);
        Assert.Equal(OrgB, results[1]);
        Assert.Null(tenant.OrganizationId);
    }

    [Fact]
    public void Double_dispose_is_safe()
    {
        var tenant = new AmbientTenantContext();
        var scope = tenant.BeginOrganization(OrgA);
        scope.Dispose();
        scope.Dispose();
        Assert.Null(tenant.OrganizationId);
    }

    [Theory]
    [InlineData(Role.Viewer, true)]
    [InlineData(Role.Analyst, true)]
    [InlineData(Role.Admin, true)]
    [InlineData(Role.Owner, true)]
    public void AdAccountsRead_is_viewer_and_above(Role role, bool granted) =>
        Assert.Equal(granted, Permissions.IsGranted(role, Permissions.AdAccountsRead));

    [Fact]
    public void No_role_or_unknown_permission_is_not_granted()
    {
        Assert.False(Permissions.IsGranted(null, Permissions.AdAccountsRead));
        Assert.False(Permissions.IsGranted(Role.Owner, "no.such.permission"));
    }
}
