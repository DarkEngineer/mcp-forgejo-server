namespace Forgejo.Tests;

using System.Net;
using System.Net.Http;
using System.Text;
using Forgejo.Client;
using Forgejo.Mcp;
using Xunit;
using StatusCode = System.Net.HttpStatusCode;

/// <summary>
/// MCP tool-surface tests for <c>update_label</c> + <c>delete_label</c>
/// (issue #39).
///
/// Wire contracts (verified via the instance's swagger + a live probe,
/// 2026-11-25, git.home.internal Forgejo 16.0.3):
/// - <c>PATCH /repos/{o}/{n}/labels/{id}</c> — <c>id</c> is an INTEGER path
///   parameter (the label's <c>id</c> field, not its name); the sparse
///   <c>EditLabelOption</c> body <c>{name?, color?, description?}</c> carries
///   only the supplied fields; 200 answers with the updated Label document.
/// - <c>DELETE /repos/{o}/{n}/labels/{id}</c> → 204 (empty body); the
///   acceptance instance answers 204 even for unknown ids (idempotent),
///   so the typed not-found answer for an unknown label is the surface's
///   name→id resolution (<c>label_not_found</c>), not the API.
///
/// Both tools address the target by id (bare integer) or by name (resolved
/// via list_labels — the same name→id contract as create_issue).
/// Acceptance criteria covered: rename/recolor round-trip, sparse body
/// (unset fields off the wire), id-addressing without a list call,
/// label_not_found (no mutation made), no_fields (no HTTP made), and the
/// delete happy path + typed not-found.
/// </summary>
public class ForgejoMcpLabelOpsToolSurfaceTests
{
    private static (ForgejoMcpToolSurface surface, TestHttpHandler handler) Build(
        IEnumerable<HttpResponseMessage>? responses = null)
    {
        var handler = new TestHttpHandler(responses);
        var client = new ForgejoClient(
            new Uri("https://git.example.com"),
            ForgejoCredentials.Anonymous(),
            retryBaseDelay: TimeSpan.Zero,
            httpClient: new HttpClient(handler));
        return (new ForgejoMcpToolSurface(client), handler);
    }

    private static HttpResponseMessage Ok(string body)
        => new(StatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NoContent()
        => new(HttpStatusCode.NoContent) { Content = new StringContent(string.Empty, Encoding.UTF8) };

    /// <summary>The repo's label set (bug → id 123) for name→id resolution.</summary>
    private const string LabelsJson = """
        [
          { "id": 123, "name": "bug", "color": "cc0000", "description": "a bug" },
          { "id": 456, "name": "enhancement", "color": "00aa00", "description": "an enhancement" }
        ]
        """;

    /// <summary>PATCH 200: the updated Label document (url is off the model, ignored).</summary>
    private const string UpdatedLabelJson = """
        { "id": 123, "name": "bug2", "color": "ff0000", "description": "new desc", "url": "https://git.example.com/api/v1/repos/o/n/labels/123" }
        """;

    // ------------------------------------------------------------------
    // update_label — happy path (name-addressed)
    // ------------------------------------------------------------------

    [Fact]
    public async Task UpdateLabel_by_name_resolves_id_and_sends_all_three_fields()
    {
        var (surface, handler) = Build(new[] { Ok(LabelsJson), Ok(UpdatedLabelJson) });

        var json = await surface.UpdateLabel("o", "n", "bug",
            label_name: "bug2", color: "ff0000", description: "new desc");

        // Two calls: the list (name→id) then the PATCH on the resolved id.
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/api/v1/repos/o/n/labels", handler.Requests[0].RequestUri!.AbsolutePath);

        var patch = handler.Requests[1];
        Assert.Equal(HttpMethod.Patch, patch.Method);
        Assert.Equal("/api/v1/repos/o/n/labels/123", patch.RequestUri!.AbsolutePath);
        var body = handler.Bodies[1];
        Assert.Contains("\"name\":\"bug2\"", body);
        Assert.Contains("\"color\":\"ff0000\"", body);
        Assert.Contains("\"description\":\"new desc\"", body);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.Equal(123, root.GetProperty("id").GetInt64());
        Assert.Equal("bug2", root.GetProperty("name").GetString());
        Assert.Equal("ff0000", root.GetProperty("color").GetString());
        Assert.Equal("new desc", root.GetProperty("description").GetString());
    }

    [Fact]
    public async Task UpdateLabel_color_only_omits_unsupplied_fields_from_the_wire()
    {
        var (surface, handler) = Build(new[] { Ok(LabelsJson), Ok(UpdatedLabelJson) });

        await surface.UpdateLabel("o", "n", "bug", color: "00ff00");

        var body = handler.Bodies[1];
        Assert.Contains("\"color\":\"00ff00\"", body);
        // Sparse body: the unset fields must NOT ride the wire (a full
        // EditLabelOption body with null name would risk clobbering the
        // label's existing name/description).
        Assert.DoesNotContain("\"name\"", body);
        Assert.DoesNotContain("\"description\"", body);
    }

    [Fact]
    public async Task UpdateLabel_by_numeric_id_makes_no_list_call()
    {
        var (surface, handler) = Build(new[] { Ok(UpdatedLabelJson) });

        var json = await surface.UpdateLabel("o", "n", "123", label_name: "bug2");

        // A bare integer string is an id — exactly one request (the PATCH),
        // no list round-trip.
        var req = handler.Requests.Single();
        Assert.Equal(HttpMethod.Patch, req.Method);
        Assert.Equal("/api/v1/repos/o/n/labels/123", req.RequestUri!.AbsolutePath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
    }

    // ------------------------------------------------------------------
    // update_label — typed errors
    // ------------------------------------------------------------------

    [Fact]
    public async Task UpdateLabel_unknown_name_returns_label_not_found_without_any_patch()
    {
        var (surface, handler) = Build(new[] { Ok(LabelsJson) });

        var json = await surface.UpdateLabel("o", "n", "ghost", color: "ff0000");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.Contains("label_not_found", error.GetProperty("message").GetString());

        // Only the list call happened — no mutation was attempted.
        var req = handler.Requests.Single();
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/v1/repos/o/n/labels", req.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task UpdateLabel_with_zero_fields_returns_no_fields_without_any_http()
    {
        var (surface, handler) = Build();

        var json = await surface.UpdateLabel("o", "n", "bug");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.Contains("no_fields", error.GetProperty("message").GetString());
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UpdateLabel_blank_label_fails_fast_with_invalid_request_and_no_http(string label)
    {
        var (surface, handler) = Build();

        var json = await surface.UpdateLabel("o", "n", label, color: "ff0000");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("invalid_request",
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(handler.Requests);
    }

    // ------------------------------------------------------------------
    // delete_label — happy path
    // ------------------------------------------------------------------

    [Fact]
    public async Task DeleteLabel_by_name_resolves_id_and_deletes()
    {
        var (surface, handler) = Build(new[] { Ok(LabelsJson), NoContent() });

        var json = await surface.DeleteLabel("o", "n", "bug");

        // Two calls: the list (name→id) then the DELETE on the resolved id.
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        var del = handler.Requests[1];
        Assert.Equal(HttpMethod.Delete, del.Method);
        Assert.Equal("/api/v1/repos/o/n/labels/123", del.RequestUri!.AbsolutePath);
        // DELETE carries no body.
        Assert.Equal(string.Empty, handler.Bodies[1]);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("bug", root.GetProperty("deleted").GetString());
    }

    [Fact]
    public async Task DeleteLabel_by_numeric_id_makes_no_list_call()
    {
        var (surface, handler) = Build(new[] { NoContent() });

        var json = await surface.DeleteLabel("o", "n", "123");

        // Exactly one request (the DELETE) — a bare integer is an id.
        var req = handler.Requests.Single();
        Assert.Equal(HttpMethod.Delete, req.Method);
        Assert.Equal("/api/v1/repos/o/n/labels/123", req.RequestUri!.AbsolutePath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), "no error expected: " + json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    // ------------------------------------------------------------------
    // delete_label — typed errors
    // ------------------------------------------------------------------

    [Fact]
    public async Task DeleteLabel_unknown_name_returns_label_not_found_without_any_delete()
    {
        var (surface, handler) = Build(new[] { Ok(LabelsJson) });

        var json = await surface.DeleteLabel("o", "n", "ghost");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.Contains("label_not_found", error.GetProperty("message").GetString());

        // Only the list call happened — no delete was attempted (matters
        // because the instance's DELETE is idempotent: 204 even for ids
        // that don't exist, so the API cannot signal the missing name).
        var req = handler.Requests.Single();
        Assert.Equal(HttpMethod.Get, req.Method);
    }

    [Fact]
    public async Task DeleteLabel_blank_label_fails_fast_with_invalid_request_and_no_http()
    {
        var (surface, handler) = Build();

        var json = await surface.DeleteLabel("o", "n", "");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("invalid_request",
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(handler.Requests);
    }
}
