using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using VovinamApi.Data;
using VovinamApi.Services;

namespace VovinamApi.Infrastructure;

internal static class Authentication
{
    internal static void AddTournamentAuthentication(this WebApplicationBuilder builder)
    {
        var jwtKey = builder.Configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(jwtKey))
        {
            throw new InvalidOperationException(
                "Jwt:Key đang rỗng. Kiểm tra biến môi trường Jwt__Key hoặc xóa giá trị này để máy chủ tự sinh khóa.");
        }

        builder.Services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (context.Request.Path.StartsWithSegments("/hubs/match") &&
                            context.Request.Query.TryGetValue("access_token", out var token))
                            context.Token = token.ToString();
                        return Task.CompletedTask;
                    },
                    // Chữ ký đúng vẫn chưa đủ: tài khoản có thể đã bị xóa, đổi mật khẩu hoặc đổi sân.
                    OnTokenValidated = async context =>
                    {
                        var services = context.HttpContext.RequestServices;
                        if (!await services.GetRequiredService<AccountSessions>().IsValidAsync(
                            context.Principal, services.GetRequiredService<ApplicationDbContext>()))
                            context.Fail("Tài khoản đã thay đổi hoặc bị xóa.");
                    },
                };
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = builder.Configuration["Jwt:Issuer"],
                    ValidAudience = builder.Configuration["Jwt:Audience"],
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey!)),
                };
            });
    }
}
