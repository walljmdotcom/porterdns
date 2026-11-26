using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The section permission check on /api/v1 endpoints, through probe endpoints in the settings section. Everyone
/// holds no flag there, DNS Administrators hold view and modify, and Administrators hold all three.
/// </summary>
public sealed class PermissionFilterTests : IClassFixture<ProbedWebService>
{
    private readonly WebServiceHarness _web;

    public PermissionFilterTests(ProbedWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData("None", "GET", "", "view")]
    [InlineData("View", "GET", "", null)]
    [InlineData("View", "POST", "", "modify")]
    [InlineData("View", "DELETE", "", "delete")]
    [InlineData("ViewModify", "POST", "", null)]
    [InlineData("ViewModify", "DELETE", "", "delete")]
    [InlineData("Delete", "DELETE", "", null)]
    [InlineData("ViewModifyDelete", "DELETE", "", null)]
    [InlineData("View", "POST", "/view", null)]
    [InlineData("None", "POST", "/view", "view")]
    [InlineData("Modify", "POST", "/view", "view")]
    public async Task TheFlagFollowsTheMethod_UnlessTheEndpointNamesOne(
        string granted,
        string method,
        string path,
        string? missingFlag
    )
    {
        string name = "perm-" + granted.ToLowerInvariant() + "-" + method.ToLowerInvariant() + path.Replace('/', '-');
        string session = await SignInWithAsync(name, Enum.Parse<PermissionFlag>(granted));

        V1Reply reply = await _web.V1Async(new HttpMethod(method), "probes/settings" + path, session: session);

        if (missingFlag is null)
        {
            reply.Expect(HttpStatusCode.NoContent);
            return;
        }

        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        ProblemDetailsTests.AssertProblemShape(reply, "required");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal("settings", required.GetProperty("section").GetString());
        Assert.Equal(missingFlag, required.GetProperty("flag").GetString());
        Assert.Equal(JsonValueKind.Null, required.GetProperty("zone").ValueKind);
    }

    [Theory]
    [InlineData("DNS Administrators", "POST", HttpStatusCode.NoContent)]
    [InlineData("DNS Administrators", "DELETE", HttpStatusCode.Forbidden)]
    [InlineData("Administrators", "DELETE", HttpStatusCode.NoContent)]
    public async Task AGroupsGrant_Counts(string group, string method, HttpStatusCode expected)
    {
        string name = "perm-group-" + group.Replace(' ', '-').ToLowerInvariant() + "-" + method.ToLowerInvariant();
        string session = await SignInWithAsync(name, PermissionFlag.None);
        AuthManager auth = _web.AuthManager;
        User user = auth.GetUser(name) ?? throw new InvalidOperationException("No user.");
        user.AddToGroup(auth.GetGroup(group) ?? throw new InvalidOperationException("No group."));

        V1Reply reply = await _web.V1Async(new HttpMethod(method), "probes/settings", session: session);

        reply.Expect(expected);
    }

    /// <summary>Permissions are read from the user at each request, so a change needs no new sign-in.</summary>
    [Fact]
    public async Task AChangedGrant_AppliesToTheNextRequest()
    {
        string session = await SignInWithAsync("perm-changed", PermissionFlag.None);
        User user = _web.AuthManager.GetUser("perm-changed") ?? throw new InvalidOperationException("No user.");

        V1Reply before = await _web.V1Async(HttpMethod.Get, "probes/settings", session: session);
        _web.AuthManager.SetPermission(PermissionSection.Settings, user, PermissionFlag.View);
        V1Reply granted = await _web.V1Async(HttpMethod.Get, "probes/settings", session: session);
        _web.AuthManager.RemovePermission(PermissionSection.Settings, user);
        V1Reply revoked = await _web.V1Async(HttpMethod.Get, "probes/settings", session: session);

        before.Expect(HttpStatusCode.Forbidden, "forbidden");
        granted.Expect(HttpStatusCode.NoContent);
        revoked.Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task WithoutASession_TheAnswerIsUnauthenticated()
    {
        V1Reply reply = await _web.V1Async(HttpMethod.Get, "probes/settings");

        reply.Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    /// <summary>
    /// The filter passes any signed-in caller to an endpoint with no <see cref="SectionPermission"/>, so each one must
    /// say who may call it. The probe that says nothing is the one the scan must find.
    /// </summary>
    [Fact]
    public void EveryApiV1Endpoint_NamesASection_AllowsAnonymous_OrLetsAnySignedInCaller()
    {
        List<string> unmarked = [];
        foreach (RouteEndpoint endpoint in _web.Endpoints.OfType<RouteEndpoint>())
        {
            string pattern = endpoint.RoutePattern.RawText ?? "";
            if (!pattern.StartsWith(ApiV1.Prefix + "/", StringComparison.Ordinal))
                continue;

            EndpointMetadataCollection metadata = endpoint.Metadata;
            if ((metadata.GetMetadata<SectionPermission>() is null)
                && (metadata.GetMetadata<IAllowAnonymous>() is null)
                && (metadata.GetMetadata<AnySignedInCaller>() is null))
            {
                IReadOnlyList<string> methods = metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"];
                unmarked.Add(string.Join(",", methods) + " " + pattern);
            }
        }

        Assert.Equal(["GET /api/v1/probes/unmarked"], unmarked);
    }

    [Theory]
    [InlineData("Allowed")]
    [InlineData("Blocked")]
    [InlineData("Unknown")]
    public void ASectionTheApiDoesntName_CantBeRequired(string section)
    {
        PermissionSection value = Enum.Parse<PermissionSection>(section);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ConventionRecorder().RequireSection(value));
    }

    [Theory]
    [InlineData("None")]
    [InlineData("ViewModify")]
    [InlineData("ViewModifyDelete")]
    public void OnlyOneFlag_CanBeRequired(string flag)
    {
        PermissionFlag value = Enum.Parse<PermissionFlag>(flag);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ConventionRecorder().RequirePermission(PermissionSection.Settings, value)
        );
    }

    private async Task<string> SignInWithAsync(string name, PermissionFlag granted)
    {
        string user = await _web.CreateUserAsync(name);

        if (granted != PermissionFlag.None)
        {
            User created = _web.AuthManager.GetUser(user) ?? throw new InvalidOperationException("No user.");
            _web.AuthManager.SetPermission(PermissionSection.Settings, created, granted);
        }

        return await _web.WebSignInAsync(user);
    }

    private sealed class ConventionRecorder : IEndpointConventionBuilder
    {
        public List<Action<EndpointBuilder>> Conventions { get; } = [];

        public void Add(Action<EndpointBuilder> convention) => Conventions.Add(convention);
    }
}
