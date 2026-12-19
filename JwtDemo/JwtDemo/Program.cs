using System.Text;
using JwtDemo.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
private readonly IServiceScopeFactory _scopeFactory;

builder.Services.AddControllers();
builder.Services.AddSingleton<UserStore>();
builder.Services.AddSingleton<TokenService>();

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
// Authentication: how a token is validated
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!)),
            ClockSkew = TimeSpan.Zero   // expire exactly on time (default is +5 min)
        };
    });

// Authorization: policies
builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("AdultOnly", p => p.RequireAssertion(ctx =>
            int.TryParse(ctx.User.FindFirst("age")?.Value, out var age) && age >= 18));

        options.AddPolicy("StaffOnly", p => p.RequireRole("Admin", "Manager"));
    });


var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthentication();

app.UseAuthorization();

app.MapControllers();

app.Run();
