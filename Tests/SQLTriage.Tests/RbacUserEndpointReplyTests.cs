/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Regression and contract tests for member m1 (INV-1): no HTTP reply under <c>/api/v1/rbac/users</c>
    /// carries <c>passwordHash</c>, and GET, POST and PUT all return the exact eight-field projection
    /// built by <see cref="ApiEndpoints.UserReply"/>.
    /// </summary>
    public sealed class RbacUserEndpointReplyTests
    {
        // Neutral test specimen (>= MinimumLocalPasswordLength = 12 chars), not a real credential.
        private const string TestLocalPassword = "TestLocalPass!2026#m1";

        private static readonly string[] ExpectedUserReplyKeys =
        {
            "createdAt",
            "displayName",
            "email",
            "enabled",
            "id",
            "lastLogin",
            "provider",
            "role",
        };

        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        private readonly ITestOutputHelper _out;

        public RbacUserEndpointReplyTests(ITestOutputHelper output) => _out = output;

        private static async Task<(ApiSurfaceHost Host, string HashBefore)> StartHostWithSeededLocalUserAsync()
        {
            var config = new RbacConfig { Enabled = true };
            config.Windows.Enabled = true;
            config.LocalPassword.Enabled = true;

            var users = new[]
            {
                new RbacUser
                {
                    Email = ApiSurfaceHost.AdminPrincipal,
                    DisplayName = "API admin",
                    Provider = AuthProviders.Windows,
                    Role = AppRoles.Admin,
                },
            };

            var host = await ApiSurfaceHost.StartAsync(
                apiKey: ApiSurfaceHost.TestApiKey,
                config: config,
                users: users);

            try
            {
                var rbac = host.Service<RbacService>();
                var outcome = rbac.AddLocalUser(
                    new RbacUser
                    {
                        Id = "u-local",
                        Email = "local@example.com",
                        DisplayName = "Initial Local",
                        Provider = AuthProviders.Local,
                        Role = AppRoles.Viewer,
                    },
                    TestLocalPassword,
                    "test");
                Assert.Equal(StoreWriteOutcome.Saved, outcome);

                var hashBefore = rbac.GetUsers().Single(u => u.Id == "u-local").PasswordHash;
                Assert.False(string.IsNullOrEmpty(hashBefore));
                return (host, hashBefore!);
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        private static async Task<HttpResponseMessage> SendApiRequestAsync(
            HttpClient client,
            HttpMethod method,
            string path,
            object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("X-API-Key", ApiSurfaceHost.TestApiKey);
            if (body != null)
            {
                request.Content = new StringContent(
                    JsonSerializer.Serialize(body),
                    Encoding.UTF8,
                    "application/json");
            }
            return await client.SendAsync(request);
        }

        private static void AssertEightUserReplyFieldsAndNoPasswordHash(JsonElement element)
        {
            Assert.Equal(JsonValueKind.Object, element.ValueKind);
            var keys = element.EnumerateObject().Select(p => p.Name).ToList();
            Assert.DoesNotContain(keys, k => string.Equals(k, "passwordHash", StringComparison.OrdinalIgnoreCase));
            var sorted = keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            Assert.Equal(ExpectedUserReplyKeys, sorted);
        }

        [Fact]
        public async Task PutUser_ReturnsEightFieldsWithoutPasswordHash_AndPreservesStoredHash()
        {
            var (host, hashBefore) = await StartHostWithSeededLocalUserAsync();
            await using var _ = host;
            using var client = ApiSurfaceHost.Client(host.LoopbackBase);

            using var response = await SendApiRequestAsync(
                client,
                HttpMethod.Put,
                "/api/v1/rbac/users/u-local",
                new
                {
                    email = "local@example.com",
                    displayName = "Local",
                    provider = "local",
                    role = "operator",
                    enabled = true,
                });

            var raw = await response.Content.ReadAsStringAsync();
            _out.WriteLine($"PUT {(int)response.StatusCode}: {raw}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using var doc = JsonDocument.Parse(raw);
            AssertEightUserReplyFieldsAndNoPasswordHash(doc.RootElement);
            Assert.Equal("u-local", doc.RootElement.GetProperty("id").GetString());
            Assert.Equal("local@example.com", doc.RootElement.GetProperty("email").GetString());
            Assert.Equal("Local", doc.RootElement.GetProperty("displayName").GetString());
            Assert.Equal("local", doc.RootElement.GetProperty("provider").GetString());
            Assert.Equal("operator", doc.RootElement.GetProperty("role").GetString());
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());

            var stored = host.Service<RbacService>().GetUsers().Single(u => u.Id == "u-local");
            Assert.Equal(hashBefore, stored.PasswordHash);
            Assert.Equal(AppRoles.Operator, stored.Role);
            Assert.Equal("Local", stored.DisplayName);
        }

        [Fact]
        public async Task PostUser_ReturnsCreatedWithEightFieldsWithoutPasswordHash()
        {
            var (host, _) = await StartHostWithSeededLocalUserAsync();
            await using var _ = host;
            using var client = ApiSurfaceHost.Client(host.LoopbackBase);

            using var response = await SendApiRequestAsync(
                client,
                HttpMethod.Post,
                "/api/v1/rbac/users",
                new
                {
                    email = "rest.added@example.com",
                    provider = "google",
                    role = "viewer",
                });

            var raw = await response.Content.ReadAsStringAsync();
            _out.WriteLine($"POST {(int)response.StatusCode}: {raw}");
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            using var doc = JsonDocument.Parse(raw);
            AssertEightUserReplyFieldsAndNoPasswordHash(doc.RootElement);
            Assert.Equal("rest.added@example.com", doc.RootElement.GetProperty("email").GetString());
            Assert.Equal("google", doc.RootElement.GetProperty("provider").GetString());
            Assert.Equal("viewer", doc.RootElement.GetProperty("role").GetString());
        }

        [Fact]
        public async Task GetUsers_ReturnsEightFieldsWithoutPasswordHash()
        {
            var (host, _) = await StartHostWithSeededLocalUserAsync();
            await using var _ = host;
            using var client = ApiSurfaceHost.Client(host.LoopbackBase);

            using var response = await SendApiRequestAsync(client, HttpMethod.Get, "/api/v1/rbac/users");
            var raw = await response.Content.ReadAsStringAsync();
            _out.WriteLine($"GET {(int)response.StatusCode}: {raw}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using var doc = JsonDocument.Parse(raw);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
            var items = doc.RootElement.EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            foreach (var item in items)
                AssertEightUserReplyFieldsAndNoPasswordHash(item);
            Assert.Contains(items, i => i.GetProperty("id").GetString() == "u-local");
        }

        [Fact]
        public void UserReply_UnderWebDefaults_SerialisesEightCamelCaseFieldsWithoutPasswordHash()
        {
            var withLastLogin = new RbacUser
            {
                Id = "u-1",
                Email = "user1@example.com",
                DisplayName = "User One",
                Provider = AuthProviders.Local,
                Sid = "S-1-5-21-1-2-3-1001",
                Role = AppRoles.Operator,
                Enabled = true,
                CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                LastLogin = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc),
                PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdA$aGFzaA",
                LastReviewedAt = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
                LastReviewedBy = "reviewer@example.com",
            };

            var withoutLastLogin = new RbacUser
            {
                Id = "u-2",
                Email = "user2@example.com",
                DisplayName = "User Two",
                Provider = AuthProviders.Local,
                Role = AppRoles.Viewer,
                Enabled = false,
                LastLogin = null,
                PasswordHash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdDI$aGFzaDI",
            };

            var json1 = JsonSerializer.Serialize(ApiEndpoints.UserReply(withLastLogin), WebJsonOptions);
            using (var doc1 = JsonDocument.Parse(json1))
            {
                AssertEightUserReplyFieldsAndNoPasswordHash(doc1.RootElement);
                Assert.Equal(JsonValueKind.String, doc1.RootElement.GetProperty("lastLogin").ValueKind);
            }

            var json2 = JsonSerializer.Serialize(ApiEndpoints.UserReply(withoutLastLogin), WebJsonOptions);
            using (var doc2 = JsonDocument.Parse(json2))
            {
                AssertEightUserReplyFieldsAndNoPasswordHash(doc2.RootElement);
                Assert.Equal(JsonValueKind.Null, doc2.RootElement.GetProperty("lastLogin").ValueKind);
            }
        }

        [Fact]
        public async Task UserEndpoints_PreserveRefusalNotFoundWriteFailureAndDeleteShapes()
        {
            var (host, hashBefore) = await StartHostWithSeededLocalUserAsync();
            await using var _ = host;
            using var client = ApiSurfaceHost.Client(host.LoopbackBase);

            // 1. PUT body WITH inbound passwordHash -> 400 refusal, stored hash untouched.
            using (var inboundHashResp = await SendApiRequestAsync(
                client,
                HttpMethod.Put,
                "/api/v1/rbac/users/u-local",
                new
                {
                    email = "local@example.com",
                    displayName = "Local",
                    provider = "local",
                    role = "operator",
                    enabled = true,
                    passwordHash = "$argon2id$v=19$m=19456,t=2,p=1$Y2FsbGVy$Y2FsbGVy",
                }))
            {
                var raw = await inboundHashResp.Content.ReadAsStringAsync();
                _out.WriteLine($"PUT inbound passwordHash {(int)inboundHashResp.StatusCode}: {raw}");
                Assert.Equal(HttpStatusCode.BadRequest, inboundHashResp.StatusCode);
                using var doc = JsonDocument.Parse(raw);
                Assert.Equal("passwordHash may not be supplied by a caller", doc.RootElement.GetProperty("error").GetString());
                Assert.Equal(hashBefore, host.Service<RbacService>().GetUsers().Single(u => u.Id == "u-local").PasswordHash);
            }

            // 2. PUT missing user -> 404.
            using (var notFoundResp = await SendApiRequestAsync(
                client,
                HttpMethod.Put,
                "/api/v1/rbac/users/missing-user",
                new
                {
                    email = "missing@example.com",
                    displayName = "Missing",
                    provider = "google",
                    role = "viewer",
                    enabled = true,
                }))
            {
                var raw = await notFoundResp.Content.ReadAsStringAsync();
                _out.WriteLine($"PUT missing {(int)notFoundResp.StatusCode}: {raw}");
                Assert.Equal(HttpStatusCode.NotFound, notFoundResp.StatusCode);
                using var doc = JsonDocument.Parse(raw);
                Assert.Equal("User not found", doc.RootElement.GetProperty("error").GetString());
            }

            // 3. PUT invalid role -> 400.
            using (var invalidRoleResp = await SendApiRequestAsync(
                client,
                HttpMethod.Put,
                "/api/v1/rbac/users/u-local",
                new
                {
                    email = "local@example.com",
                    displayName = "Local",
                    provider = "local",
                    role = "superadmin",
                    enabled = true,
                }))
            {
                var raw = await invalidRoleResp.Content.ReadAsStringAsync();
                _out.WriteLine($"PUT invalid role {(int)invalidRoleResp.StatusCode}: {raw}");
                Assert.Equal(HttpStatusCode.BadRequest, invalidRoleResp.StatusCode);
                using var doc = JsonDocument.Parse(raw);
                Assert.StartsWith("Invalid role.", doc.RootElement.GetProperty("error").GetString());
            }

            // 4. PUT store write fails -> 500 error envelope from DescribeUserStoreWrite, no passwordHash key.
            var rbac = host.Service<RbacService>();
            var usersPath = Path.Combine(Path.GetDirectoryName(rbac.SignOutGenerations.FilePath)!, "rbac-users.json");
            var blockerDir = usersPath + ".tmp";
            Directory.CreateDirectory(blockerDir);
            try
            {
                using var writeFailResp = await SendApiRequestAsync(
                    client,
                    HttpMethod.Put,
                    "/api/v1/rbac/users/u-local",
                    new
                    {
                        email = "local@example.com",
                        displayName = "ShouldFail",
                        provider = "local",
                        role = "operator",
                        enabled = true,
                    });
                var raw = await writeFailResp.Content.ReadAsStringAsync();
                _out.WriteLine($"PUT write failure {(int)writeFailResp.StatusCode}: {raw}");
                Assert.Equal(HttpStatusCode.InternalServerError, writeFailResp.StatusCode);
                using var doc = JsonDocument.Parse(raw);
                var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
                Assert.DoesNotContain(keys, k => string.Equals(k, "passwordHash", StringComparison.OrdinalIgnoreCase));
                Assert.StartsWith("The user store could not be written", doc.RootElement.GetProperty("error").GetString());

                var storedAfterFail = rbac.GetUsers().Single(u => u.Id == "u-local");
                Assert.Equal(AppRoles.Viewer, storedAfterFail.Role);
                Assert.Equal("Initial Local", storedAfterFail.DisplayName);
                Assert.Equal(hashBefore, storedAfterFail.PasswordHash);
            }
            finally
            {
                if (Directory.Exists(blockerDir))
                    Directory.Delete(blockerDir, recursive: true);
            }

            // 5. DELETE -> 200 with exact { deleted = true, id = "u-local" }, no user/passwordHash.
            using (var deleteResp = await SendApiRequestAsync(client, HttpMethod.Delete, "/api/v1/rbac/users/u-local"))
            {
                var raw = await deleteResp.Content.ReadAsStringAsync();
                _out.WriteLine($"DELETE {(int)deleteResp.StatusCode}: {raw}");
                Assert.Equal(HttpStatusCode.OK, deleteResp.StatusCode);
                using var doc = JsonDocument.Parse(raw);
                var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { "deleted", "id" }, keys);
                Assert.True(doc.RootElement.GetProperty("deleted").GetBoolean());
                Assert.Equal("u-local", doc.RootElement.GetProperty("id").GetString());
                Assert.DoesNotContain(rbac.GetUsers(), u => u.Id == "u-local");
            }
        }
    }
}
