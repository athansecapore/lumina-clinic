using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

var hasher = new PasswordHasher<string>();
if (args is ["--hash-password"]) {
    var password = Console.ReadLine() ?? "";
    if (password.Length < 16) throw new ArgumentException("Use at least 16 characters.");
    Console.WriteLine(hasher.HashPassword("admin", password));
    return;
}
var b = WebApplication.CreateBuilder(args);
string Required(string k) => b.Configuration[k] ?? throw new InvalidOperationException($"Missing configuration: {k}");
var db = Required("ConnectionStrings:Clinic");
var adminHash = Required("Admin:PasswordHash");
var keyBytes = Convert.FromBase64String(Required("Jwt:Key"));
if (keyBytes.Length < 32) throw new InvalidOperationException("JWT signing key must contain at least 32 random bytes.");
var key = new SymmetricSecurityKey(keyBytes);
const string issuer = "lumina-api", audience = "lumina-admin";
b.Services.AddSingleton(NpgsqlDataSource.Create(db));
b.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
    o.TokenValidationParameters = new TokenValidationParameters {
        ValidateIssuer = true, ValidIssuer = issuer, ValidateAudience = true, ValidAudience = audience,
        ValidateIssuerSigningKey = true, IssuerSigningKey = key, ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(15)
    });
b.Services.AddAuthorization(o => o.AddPolicy("admin", p => p.RequireRole("admin")));
b.Services.AddRateLimiter(o => {
    o.RejectionStatusCode = 429;
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter("admin-login",
       _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("booking", ctx => RateLimitPartition.GetFixedWindowLimiter("demo-booking",
       _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var origin = b.Configuration["Frontend:Origin"] ?? "https://athansecapore.github.io";
b.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(origin).WithMethods("GET","POST","PATCH").WithHeaders("Authorization","Content-Type")));
var app = b.Build();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/health", async (NpgsqlDataSource ds, CancellationToken ct) => {
    await using var cmd = ds.CreateCommand("SELECT 1 FROM treatments LIMIT 1");
    await cmd.ExecuteScalarAsync(ct);
    return Results.Ok(new { status = "ok", mode = "demo" });
});
app.MapPost("/api/auth/login", IResult (LoginRequest req) => {
    if (req.Password is null || req.Password.Length > 256 || req.Username != "admin" ||
        hasher.VerifyHashedPassword("admin", adminHash, req.Password) == PasswordVerificationResult.Failed)
        return Results.Unauthorized();
    var expires = DateTime.UtcNow.AddMinutes(20);
    var token = new JwtSecurityToken(issuer, audience,
        new[] { new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, "admin") },
        expires: expires, signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
    return Results.Ok(new { accessToken = new JwtSecurityTokenHandler().WriteToken(token), expiresUtc = expires });
}).RequireRateLimiting("login");
app.MapGet("/api/treatments", async (NpgsqlDataSource ds, CancellationToken ct) => {
    await using var cmd = ds.CreateCommand("SELECT id,name,price,minutes FROM treatments ORDER BY id");
    await using var r = await cmd.ExecuteReaderAsync(ct);
    var rows = new List<object>();
    while (await r.ReadAsync(ct)) rows.Add(new { id=r.GetString(0), name=r.GetString(1), price=r.GetDecimal(2), minutes=r.GetInt32(3) });
    return Results.Ok(rows);
});
app.MapGet("/api/availability", async Task<IResult> (string treatmentId, DateOnly date, NpgsqlDataSource ds, CancellationToken ct) => {
    var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime;
    var day = date.ToDateTime(TimeOnly.MinValue);
    if (day.Date < now.Date || day.Date > now.Date.AddDays(90)) return Results.BadRequest(new { error = "Choose a date within 90 days." });
    if (date.DayOfWeek == DayOfWeek.Sunday) return Results.Ok(new { date, times = Array.Empty<string>() });
    await using var conn = await ds.OpenConnectionAsync(ct);
    await using var treatment = new NpgsqlCommand("SELECT minutes FROM treatments WHERE id=@id",conn);
    treatment.Parameters.AddWithValue("id",treatmentId);
    if (await treatment.ExecuteScalarAsync(ct) is not int minutes) return Results.NotFound();
    await using var cmd = new NpgsqlCommand("SELECT start_at,end_at FROM appointments WHERE status <> 'Cancelled' AND start_at < @next AND end_at > @day",conn);
    cmd.Parameters.AddWithValue("day",day); cmd.Parameters.AddWithValue("next",day.AddDays(1));
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    var occupied = new List<(DateTime Start, DateTime End)>();
    while(await reader.ReadAsync(ct)) occupied.Add((reader.GetDateTime(0),reader.GetDateTime(1)));
    var times = new List<string>();
    for (var start=day.AddHours(10);start.AddMinutes(minutes)<=day.AddHours(18);start=start.AddMinutes(30)) {
        if(start<=now || start>now.AddDays(90) || occupied.Any(x=>x.Start<start.AddMinutes(minutes)&&x.End>start)) continue;
        times.Add(start.ToString("HH:mm",System.Globalization.CultureInfo.InvariantCulture));
    }
    return Results.Ok(new { date, times });
});
app.MapPost("/api/appointments", async Task<IResult> (BookingRequest req, NpgsqlDataSource ds, CancellationToken ct) => {
    if (string.IsNullOrWhiteSpace(req.Alias) || req.Alias.Length > 80 || !req.Alias.StartsWith("Demo ", StringComparison.OrdinalIgnoreCase) ||
        string.IsNullOrWhiteSpace(req.TreatmentId) || req.TreatmentId.Length > 64)
        return Results.BadRequest(new { error = "Use a fictional alias starting with Demo." });
    var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime;
    var start = req.Date.ToDateTime(req.Time);
    if (start <= now || start > now.AddDays(90) || start.DayOfWeek == DayOfWeek.Sunday ||
        req.Time.Minute % 30 != 0 || req.Time.Second != 0 || req.Time.Ticks % TimeSpan.TicksPerSecond != 0 || start.TimeOfDay < TimeSpan.FromHours(10))
        return Results.BadRequest(new { error = "Select a future half-hour slot within demo clinic hours." });
    await using var conn = await ds.OpenConnectionAsync(ct);
    await using var lookup = new NpgsqlCommand("SELECT minutes FROM treatments WHERE id=@id",conn);
    lookup.Parameters.AddWithValue("id",req.TreatmentId);
    if (await lookup.ExecuteScalarAsync(ct) is not int minutes) return Results.NotFound();
    var end = start.AddMinutes(minutes);
    if (end.Date != start.Date || end.TimeOfDay > TimeSpan.FromHours(18))
        return Results.BadRequest(new { error = "Treatment exceeds closing time." });
    var id=Guid.NewGuid();
    await using var cmd = new NpgsqlCommand("INSERT INTO appointments(id,treatment_id,alias,start_at,end_at) VALUES(@id,@t,@a,@s,@e)",conn);
    cmd.Parameters.AddWithValue("id",id); cmd.Parameters.AddWithValue("t",req.TreatmentId);
    cmd.Parameters.AddWithValue("a",req.Alias.Trim()); cmd.Parameters.AddWithValue("s",start); cmd.Parameters.AddWithValue("e",end);
    try { await cmd.ExecuteNonQueryAsync(ct); }
    catch (PostgresException e) when(e.SqlState=="23P01") { return Results.Conflict(new {error="Slot unavailable."}); }
    return Results.Ok(new { id,status="Pending" });
}).RequireRateLimiting("booking");
var admin = app.MapGroup("/api/admin").RequireAuthorization("admin");
admin.MapGet("/appointments", async (NpgsqlDataSource ds, CancellationToken ct) => {
    await using var cmd=ds.CreateCommand("SELECT id,treatment_id,alias,start_at,end_at,status FROM appointments ORDER BY start_at LIMIT 200");
    await using var r=await cmd.ExecuteReaderAsync(ct);
    var rows=new List<object>();
    while(await r.ReadAsync(ct)) rows.Add(new {id=r.GetGuid(0),treatmentId=r.GetString(1),alias=r.GetString(2),startAt=r.GetDateTime(3),endAt=r.GetDateTime(4),status=r.GetString(5)});
    return Results.Ok(rows);
});
admin.MapPatch("/appointments/{id:guid}", async Task<IResult> (Guid id, StatusRequest req, NpgsqlDataSource ds, CancellationToken ct) => {
    if (req.Status is not ("Pending" or "Confirmed" or "Completed" or "Cancelled")) return Results.BadRequest();
    await using var cmd=ds.CreateCommand("UPDATE appointments SET status=@s WHERE id=@id");
    cmd.Parameters.AddWithValue("s",req.Status); cmd.Parameters.AddWithValue("id",id);
    try { return await cmd.ExecuteNonQueryAsync(ct)==0 ? Results.NotFound() : Results.NoContent(); }
    catch(PostgresException e) when(e.SqlState=="23P01"){return Results.Conflict(new {error="Slot unavailable."});}
});
admin.MapPatch("/appointments/{id:guid}/schedule", async Task<IResult> (Guid id, ScheduleRequest req, NpgsqlDataSource ds, CancellationToken ct) => {
    var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime;
    var start=req.Date.ToDateTime(req.Time);
    if(start<=now || start>now.AddDays(90) || start.DayOfWeek==DayOfWeek.Sunday || req.Time.Minute%30!=0 ||
       req.Time.Second!=0 || req.Time.Ticks%TimeSpan.TicksPerSecond!=0 || start.TimeOfDay<TimeSpan.FromHours(10) ||
       start.TimeOfDay>=TimeSpan.FromHours(18)) return Results.BadRequest(new {error="Invalid clinic time."});
    await using var cmd=ds.CreateCommand("""
        UPDATE appointments SET start_at=@start,end_at=@start+(end_at-start_at)
        WHERE id=@id AND status IN ('Pending','Confirmed')
        AND @start+(end_at-start_at)<=@close
        """);
    cmd.Parameters.AddWithValue("start",start);cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("close",start.Date.AddHours(18));
    try { return await cmd.ExecuteNonQueryAsync(ct)==0 ? Results.BadRequest(new {error="Appointment cannot be rescheduled to this time."}) : Results.NoContent(); }
    catch(PostgresException e) when(e.SqlState=="23P01"){return Results.Conflict(new {error="Slot unavailable."});}
});
app.Run();
record LoginRequest(string Username,string Password);
record BookingRequest(string TreatmentId,DateOnly Date,TimeOnly Time,string Alias);
record StatusRequest(string Status);
record ScheduleRequest(DateOnly Date,TimeOnly Time);
