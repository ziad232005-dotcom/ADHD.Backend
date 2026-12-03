using System.Security.Cryptography;
using System.Text;
using ADHD.Backend.Auth;
using Microsoft.AspNetCore.RateLimiting;

namespace ADHD.Backend.Shadows;

public sealed record RejectRequest(string? Reason);
public sealed record InfoRequest(string? Message);

public sealed record ShadowLoginRequest(string? Email, string? Password);

public sealed record ChangePasswordRequest(
    string? Email,
    string? CurrentPassword,
    string? NewPassword);

/// <summary>
/// Shadow Teachers apply, the admin approves, parents read the approved list.
/// </summary>
public static class ShadowEndpoints
{
    public const string AdminPolicy = "shadow-admin";

    public static void MapShadowEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/shadows", Apply)
            .RequireRateLimiting(RateLimitPolicies.Send);

        app.MapPost("/api/shadows/login", Login)
            .RequireRateLimiting(RateLimitPolicies.Verify);

        app.MapPost("/api/shadows/change-password", ChangePassword)
            .RequireRateLimiting(RateLimitPolicies.Verify);

        app.MapGet("/api/shadows", Approved)
            .RequireRateLimiting(RateLimitPolicies.Verify);

        var admin = app.MapGroup("/api/admin/shadows")
            .RequireRateLimiting(AdminPolicy);

        admin.MapGet("", AdminList);
        admin.MapGet("{id:int}/documents/{index:int}", AdminDocument);
        admin.MapGet("{id:int}/photo", AdminPhoto);
        admin.MapPost("{id:int}/approve", AdminApprove);
        admin.MapPost("{id:int}/reject", AdminReject);
        admin.MapPost("{id:int}/under-verification", AdminUnderVerification);
        admin.MapPost("{id:int}/request-info", AdminRequestInfo);
    }

    private static IResult Apply(
        ShadowApplicationRequest request,
        ShadowStore store)
    {
        var error = ShadowValidation.Validate(request, out var application);
        if (error is not null || application is null)
        {
            return Results.BadRequest(new
            {
                message = error ?? "The application is not valid."
            });
        }

        var saved = store.Add(application);
        if (saved is null)
        {
            return Results.Problem(
                "Applications are closed right now. Please try later.");
        }

        return Results.Ok(new { id = saved.Id });
    }

    private static IResult Approved(ShadowStore store)
    {
        var shadows = store.WithStatus(ShadowStatus.Approved).Select(s => new
        {
            s.Id,
            s.Name,
            s.Governorate,
            s.YearsExperience,
            s.Qualification,
            s.University,
            s.CurrentWorkplace,
            s.ChildExperience,
            s.AdhdExperience,
            s.Skills,
            Phone = s.Mobile,
            s.Email
        });

        return Results.Ok(new { shadows });
    }

    // ---- Admin ----

    /// <summary>
    /// Null when the password is right, otherwise the answer to send back.
    /// </summary>
    private static IResult? CheckAdmin(HttpContext context, IConfiguration configuration)
    {
        var expected = configuration["Admin:Password"];
        if (string.IsNullOrEmpty(expected))
        {
            return Results.Problem(
                "The admin password is not set on the server.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var given = context.Request.Headers["X-Admin-Password"].ToString();

        // Compare hashes so the length of the password does not leak.
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(given));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b)
            ? null
            : Results.Json(
                new { message = "Wrong password." },
                statusCode: StatusCodes.Status401Unauthorized);
    }

    private static IResult AdminList(
        HttpContext context,
        IConfiguration configuration,
        ShadowStore store,
        string? status)
    {
        if (CheckAdmin(context, configuration) is { } denied) return denied;

        var wanted = Enum.TryParse<ShadowStatus>(status, true, out var parsed)
            ? parsed
            : ShadowStatus.Pending;

        return Results.Ok(new
        {
            shadows = store.WithStatus(wanted).Select(r => r.WithoutSecrets())
        });
    }

    private static IResult AdminDocument(
        int id,
        int index,
        HttpContext context,
        IConfiguration configuration,
        ShadowStore store)
    {
        if (CheckAdmin(context, configuration) is { } denied) return denied;

        var document = store.Document(id, index);
        return document is null
            ? Results.NotFound(new { message = "No such document." })
            : Results.File(document.Value.Path, document.Value.ContentType);
    }

    private static IResult AdminPhoto(
        int id,
        HttpContext context,
        IConfiguration configuration,
        ShadowStore store)
    {
        if (CheckAdmin(context, configuration) is { } denied) return denied;

        var photo = store.Photo(id);
        return photo is null
            ? Results.NotFound(new { message = "No photo." })
            : Results.File(photo.Value.Path, photo.Value.ContentType);
    }

    private static async Task<IResult> AdminApprove(
        int id,
        HttpContext context,
        IConfiguration configuration,
        ShadowStore store,
        CancellationToken cancellationToken)
    {
        if (CheckAdmin(context, configuration) is { } denied) return denied;

        var record = store.Find(id);
        if (record is null)
        {
            return Results.NotFound(new { message = "No such application." });
        }
        if (record.Status == ShadowStatus.Approved)
        {
            return Results.Conflict(new { message = "Already approved." });
        }

        // The email goes first: if it cannot be sent the application stays
        // pending, so the teacher is never approved without knowing it.
        var password = ShadowPasswords.GenerateTemporary();
        var sent = await MailSender.SendAsync(
            configuration,
            record.Email,
            "Your MAZID application was accepted",
            ApprovedBody(record.Name, record.Email, password),
            cancellationToken);
        if (!sent)
        {
            return Results.Problem(
                detail: "The email could not be sent, so the application " +
                        "was not approved. Please try again.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return store.Approve(id, ShadowPasswords.Hash(password))
            ? Results.Ok(new { message = "Approved.", emailSent = true })
            : Results.NotFound(new { message = "No such application." });
    }

    private static async Task<IResult> AdminReject(
        int id,
        RejectRequest request,
        HttpContext context,
        IConfiguration configuration,
        ShadowStore store,
        CancellationToken cancellationToken)
    {
        if (CheckAdmin(context, configuration) is { } denied) return denied;

        var reason = request.Reason?.Trim();
        if (reason is { Length: > 300 }) reason = reason[..300];

        var record = store.Find(id);
        if (record is null || !store.Review(id, ShadowStatus.Rejected, reason))
        {
            return Results.NotFound(new { message = "No such application." });
        }

        var sent = await MailSender.SendAsync(
            configuration,
            record.Email,
            "About your MAZID application",
            RejectedBody(record.Name, reason),
            cancellationToken);
        if (sent) store.MarkNotified(id);

        return Results.Ok(new { message = "Rejected.", emailSent = sent });
    }

    private static IResult AdminUnderVerification(
        int id,
        HttpContext context,
        IConfiguration configuration,
        ShadowStore store)
    {
        if (CheckAdmin(context, configuration) is { } denied) return denied;

        return store.Review(id, ShadowStatus.UnderVerification, null)
            ? Results.Ok(new { message = "Moved to under verification." })
            : Results.NotFound(new { message = "No such application." });
    }

    private static async Task<IResult> AdminRequestInfo(
        int id,
        InfoRequest request,
        HttpContext context,
        IConfiguration configuration,
        ShadowStore store,
        CancellationToken cancellationToken)
    {
        if (CheckAdmin(context, configuration) is { } denied) return denied;

        var message = request.Message?.Trim();
        if (string.IsNullOrWhiteSpace(message))
        {
            return Results.BadRequest(new { message = "Write what the teacher should add." });
        }
        if (message.Length > 300) message = message[..300];

        var record = store.Find(id);
        if (record is null || !store.Review(id, ShadowStatus.InfoRequired, message))
        {
            return Results.NotFound(new { message = "No such application." });
        }

        var sent = await MailSender.SendAsync(
            configuration,
            record.Email,
            "More information needed for your MAZID application",
            InfoRequiredBody(record.Name, message),
            cancellationToken);
        if (sent) store.MarkNotified(id);

        return Results.Ok(new { message = "Information requested.", emailSent = sent });
    }

    private static IResult Login(ShadowLoginRequest request, ShadowStore store)
    {
        var teacher = Authenticate(request.Email, request.Password, store);
        if (teacher is null)
        {
            return Results.Json(
                new { message = "Wrong email or password." },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return Results.Ok(new
        {
            id = teacher.Id,
            name = teacher.Name,
            mustChangePassword = teacher.MustChangePassword
        });
    }

    private static IResult ChangePassword(
        ChangePasswordRequest request,
        ShadowStore store)
    {
        var next = request.NewPassword ?? "";
        if (next.Length < ShadowPasswords.MinLength ||
            next.Length > ShadowPasswords.MaxLength)
        {
            return Results.BadRequest(new
            {
                message = $"The new password must be {ShadowPasswords.MinLength} " +
                          $"to {ShadowPasswords.MaxLength} characters."
            });
        }
        if (next == request.CurrentPassword)
        {
            return Results.BadRequest(new
            {
                message = "The new password must be different from the old one."
            });
        }

        var teacher = Authenticate(request.Email, request.CurrentPassword, store);
        if (teacher is null)
        {
            return Results.Json(
                new { message = "Wrong email or password." },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        store.SetPassword(teacher.Id, ShadowPasswords.Hash(next));
        return Results.Ok(new { message = "Password changed." });
    }

    /// <summary>The approved teacher when email and password match.</summary>
    private static ShadowRecord? Authenticate(
        string? email,
        string? password,
        ShadowStore store)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        var teacher = store.FindApprovedByEmail(email.Trim());
        return teacher is not null &&
               ShadowPasswords.Verify(password, teacher.PasswordHash)
            ? teacher
            : null;
    }

    private static string ApprovedBody(string name, string email, string password) =>
        $"Hello {name},\n\n" +
        "Your application to join MAZID as a Shadow Teacher was accepted.\n\n" +
        $"Email: {email}\n" +
        $"Temporary password: {password}\n\n" +
        "Please sign in and change this password right away.\n\n" +
        "MAZID Team";

    private static string InfoRequiredBody(string name, string message) =>
        $"Hello {name},\n\n" +
        "Thank you for applying to join MAZID as a Shadow Teacher. " +
        "We need a little more information before we can finish checking your application.\n\n" +
        $"Please add: {message}\n\n" +
        "You can update your application with the details above.\n\n" +
        "MAZID Team";

    private static string RejectedBody(string name, string? reason) =>
        $"Hello {name},\n\n" +
        "Thank you for applying to join MAZID as a Shadow Teacher. " +
        "We are sorry, your application was not accepted this time.\n\n" +
        (string.IsNullOrWhiteSpace(reason) ? "" : $"Reason: {reason}\n\n") +
        "You can fix the details and apply again.\n\n" +
        "MAZID Team";
}
