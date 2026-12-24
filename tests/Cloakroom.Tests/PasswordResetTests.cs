using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

public class PasswordResetTests
{
    private static readonly Guid AdminId = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static CurrentAccount Admin => new() { Id = AdminId, IsAdmin = true };

    private sealed class Revocations
    {
        public List<Guid> Accounts { get; } = [];
        public Task Revoke(CloakroomDb _, Guid id) { Accounts.Add(id); return Task.CompletedTask; }
    }

    private sealed class FakeMailer : IResetMailer
    {
        public List<(string To, string Link)> Sent { get; } = [];
        public Task SendAsync(string to, string displayName, string link, TimeSpan validFor, CancellationToken ct)
        {
            Sent.Add((to, link));
            return Task.CompletedTask;
        }
    }

    private sealed class FailingMailer : IResetMailer
    {
        public Task SendAsync(string to, string displayName, string link, TimeSpan validFor, CancellationToken ct) =>
            throw new InvalidOperationException("email service unavailable");
    }

    private static async Task<Account> AddAccountAsync(TestDb store, string email = "sam@example.com", bool revoked = false)
    {
        await using var db = store.Open(Guid.Empty);
        var account = new Account { Email = email, DisplayName = "Sam", RevokedAt = revoked ? DateTimeOffset.UtcNow : null };
        account.PasswordHash = new PasswordHasher<Account>().HashPassword(account, "old password 123");
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        return account;
    }

    private static PasswordResetService Service(CloakroomDb db, Revocations? revocations = null) =>
        new(db, (revocations ?? new Revocations()).Revoke);

    private static string TokenOf(string link) => Uri.UnescapeDataString(link[(link.IndexOf("token=", StringComparison.Ordinal) + 6)..]);

    [Fact]
    public async Task A_working_link_names_its_account_and_a_used_one_doesnt()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);
        var token = await Service(db).AdminLinkAsync(Admin, account.Id);

        Assert.Equal(account.Email, await Service(db).EmailForAsync(token));
        await Service(db).ResetAsync(token, "new password 456");
        await Assert.ThrowsAsync<ServiceException>(() => Service(db).EmailForAsync(token));
        await Assert.ThrowsAsync<ServiceException>(() => Service(db).EmailForAsync("not-a-token"));
    }

    [Fact]
    public async Task A_link_resets_once_bumps_the_stamp_and_signs_out_everywhere()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        var revocations = new Revocations();
        string token;
        await using (var db = store.Open(Guid.Empty)) token = await Service(db).AdminLinkAsync(Admin, account.Id);

        await using (var db = store.Open(Guid.Empty))
        {
            var reset = await Service(db, revocations).ResetAsync(token, "new password 456");
            Assert.Equal(account.SecurityStamp + 1, reset.SecurityStamp);
            Assert.NotEqual(PasswordVerificationResult.Failed, new PasswordHasher<Account>().VerifyHashedPassword(reset, reset.PasswordHash, "new password 456"));
        }
        Assert.Equal([account.Id], revocations.Accounts);

        await using (var db = store.Open(Guid.Empty))
            await Assert.ThrowsAsync<ServiceException>(() => Service(db).ResetAsync(token, "another password 789"));
    }

    [Fact]
    public async Task Only_a_hash_of_the_link_is_stored()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);
        var token = await Service(db).AdminLinkAsync(Admin, account.Id);

        var saved = await db.PasswordResets.SingleAsync(Ct);
        Assert.Equal(Secrets.Hash(token), saved.TokenHash);
        Assert.DoesNotContain(token, saved.TokenHash);
        Assert.Equal(AdminId, saved.CreatedById);
    }

    [Fact]
    public async Task An_expired_link_doesnt_work()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);
        var token = await Service(db).AdminLinkAsync(Admin, account.Id);
        (await db.PasswordResets.SingleAsync(Ct)).ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync(Ct);

        await Assert.ThrowsAsync<ServiceException>(() => Service(db).ResetAsync(token, "new password 456"));
    }

    [Fact]
    public async Task A_new_link_replaces_the_old_one()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);
        var first = await Service(db).AdminLinkAsync(Admin, account.Id);
        var second = await Service(db).AdminLinkAsync(Admin, account.Id);

        await Assert.ThrowsAsync<ServiceException>(() => Service(db).ResetAsync(first, "new password 456"));
        await Service(db).ResetAsync(second, "new password 456");
    }

    [Fact]
    public async Task A_short_password_is_refused_without_using_up_the_link()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);
        var token = await Service(db).AdminLinkAsync(Admin, account.Id);

        var error = await Assert.ThrowsAsync<ServiceException>(() => Service(db).ResetAsync(token, "short"));
        Assert.Contains("10 characters", error.Message);
        await Service(db).ResetAsync(token, "long enough now");
    }

    [Fact]
    public async Task A_revoked_account_cant_reset_or_get_a_link()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);
        var token = await Service(db).AdminLinkAsync(Admin, account.Id);
        (await db.Accounts.SingleAsync(Ct)).RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(Ct);

        await Assert.ThrowsAsync<ServiceException>(() => Service(db).ResetAsync(token, "new password 456"));
        await Assert.ThrowsAsync<ServiceException>(() => Service(db).AdminLinkAsync(Admin, account.Id));
    }

    [Fact]
    public async Task Only_the_admin_makes_links_and_not_for_themselves()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);

        var notAdmin = await Assert.ThrowsAsync<ServiceException>(() => Service(db).AdminLinkAsync(new CurrentAccount { Id = Guid.NewGuid() }, account.Id));
        Assert.Equal(403, notAdmin.Status);
        await Assert.ThrowsAsync<ServiceException>(() => Service(db).AdminLinkAsync(new CurrentAccount { Id = account.Id, IsAdmin = true }, account.Id));
        Assert.Empty(await db.PasswordResets.ToListAsync(Ct));
    }

    [Fact]
    public async Task Asking_by_email_answers_the_same_for_known_and_unknown_addresses()
    {
        using var store = new TestDb();
        await AddAccountAsync(store);
        var queue = new ResetMailQueue(enabled: true);

        var known = queue.Request("Sam@Example.com", "https://cloakroom.test");
        var unknown = queue.Request("nobody@example.com", "https://cloakroom.test");
        Assert.Equal(known, unknown);
        Assert.Equal(200, known.Status);

        // Only the real account gets an email, after the answer has gone back.
        var mailer = new FakeMailer();
        await using var db = store.Open(Guid.Empty);
        while (queue.Reader.TryRead(out var request))
            await Service(db).EmailLinkAsync(request.Email, request.BaseUrl, mailer, Ct);
        var sent = Assert.Single(mailer.Sent);
        Assert.Equal("sam@example.com", sent.To);
        Assert.StartsWith("https://cloakroom.test/#/reset?token=", sent.Link);
        Assert.Null((await db.PasswordResets.SingleAsync(Ct)).CreatedById);

        await Service(db).ResetAsync(TokenOf(sent.Link), "new password 456");
    }

    [Fact]
    public void Email_requests_are_refused_when_no_sender_is_set_up()
    {
        var reply = new ResetMailQueue(enabled: false).Request("sam@example.com", "https://cloakroom.test");
        Assert.Equal(400, reply.Status);
        Assert.Contains("household admin", reply.Message);
    }

    [Fact]
    public async Task One_address_gets_one_email_per_cooldown()
    {
        using var store = new TestDb();
        await AddAccountAsync(store);
        var mailer = new FakeMailer();
        await using var db = store.Open(Guid.Empty);

        Assert.True(await Service(db).EmailLinkAsync("sam@example.com", "https://cloakroom.test", mailer, Ct));
        Assert.False(await Service(db).EmailLinkAsync("sam@example.com", "https://cloakroom.test", mailer, Ct));
        Assert.Single(mailer.Sent);
    }

    [Fact]
    public async Task If_signing_out_everywhere_fails_the_reset_doesnt_happen()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        string token;
        await using (var db = store.Open(Guid.Empty)) token = await Service(db).AdminLinkAsync(Admin, account.Id);

        await using (var db = store.Open(Guid.Empty))
        {
            var failing = new PasswordResetService(db, (_, _) => throw new InvalidOperationException("database went away"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ResetAsync(token, "new password 456"));
        }

        await using (var db = store.Open(Guid.Empty))
        {
            var unchanged = await db.Accounts.SingleAsync(Ct);
            Assert.Equal(account.SecurityStamp, unchanged.SecurityStamp);
            Assert.NotEqual(PasswordVerificationResult.Failed, new PasswordHasher<Account>().VerifyHashedPassword(unchanged, unchanged.PasswordHash, "old password 123"));
            await Service(db).ResetAsync(token, "new password 456");
        }
    }

    [Fact]
    public async Task A_failed_send_doesnt_use_up_the_cooldown_or_replace_older_links()
    {
        using var store = new TestDb();
        var account = await AddAccountAsync(store);
        await using var db = store.Open(Guid.Empty);
        var adminLink = await Service(db).AdminLinkAsync(Admin, account.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(db).EmailLinkAsync("sam@example.com", "https://cloakroom.test", new FailingMailer(), Ct));
        var left = Assert.Single(await db.PasswordResets.ToListAsync(Ct));
        Assert.Null(left.RevokedAt);

        // Trying again straight away sends, and only then does the emailed link replace the admin's.
        var mailer = new FakeMailer();
        Assert.True(await Service(db).EmailLinkAsync("sam@example.com", "https://cloakroom.test", mailer, Ct));
        await Assert.ThrowsAsync<ServiceException>(() => Service(db).ResetAsync(adminLink, "new password 456"));
        await Service(db).ResetAsync(TokenOf(Assert.Single(mailer.Sent).Link), "new password 456");
    }

    [Fact]
    public async Task Revoked_accounts_get_no_email()
    {
        using var store = new TestDb();
        await AddAccountAsync(store, revoked: true);
        var mailer = new FakeMailer();
        await using var db = store.Open(Guid.Empty);

        Assert.False(await Service(db).EmailLinkAsync("sam@example.com", "https://cloakroom.test", mailer, Ct));
        Assert.Empty(mailer.Sent);
    }

    [Fact]
    public void The_email_has_the_link_its_expiry_and_an_out()
    {
        var mail = ResetEmail.Compose("Sam <3", "https://cloakroom.test/#/reset?token=abc&x=1", PasswordResetService.EmailLifetime);
        Assert.Contains("https://cloakroom.test/#/reset?token=abc&x=1", mail.Text);
        Assert.Contains("expires in an hour", mail.Text);
        Assert.Contains("If you didn't ask for this, you can ignore it.", mail.Text);
        Assert.Contains("Sam &lt;3", mail.Html);
        Assert.Contains("token=abc&amp;x=1", mail.Html);
    }
}
