using System.Text.Json.Serialization;
using AiControlCenter.ControlPlane.Api;
using AiControlCenter.ControlPlane.Api.Grpc;
using AiControlCenter.ControlPlane.Application;
using AiControlCenter.ControlPlane.Infrastructure;
using AiControlCenter.ControlPlane.Infrastructure.Persistence;
using AiControlCenter.Grpc.Contracts.V1;
using AiControlCenter.Observability;
using AiControlCenter.Security;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddExceptionHandler<ControlPlaneExceptionHandler>();
builder.Services.AddApiFoundation();
//Метод реєструє повну JWT authentication для поточного сервісу.
builder.Services.AddPlatformAuthentication(builder.Configuration);
builder.Services.AddPlatformAuthorization();
builder.Services.AddControlPlaneApplication();
builder.Services.AddValidatorsFromAssemblyContaining<UpdateDirectionRequest>();
builder.Services.AddControlPlaneInfrastructure(builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddHealthChecks()
    .AddDbContextCheck<ControlPlaneDbContext>("control-plane-database", tags: ["ready"]);
builder.Services.AddGrpc();
builder.Services.AddScoped<IAgentModelRouteValidator, AgentModelRouteValidator>();
builder.Services.AddGrpcClient<AiProviderExecution.AiProviderExecutionClient>(options =>
{
    options.Address = new Uri(builder.Configuration["IntegrationsGrpc:Address"]
        ?? "http://integrations-api:8081");
});
builder.Services.AddGrpcClient<AgentRuntimeExecution.AgentRuntimeExecutionClient>(options =>
{
    options.Address = new Uri(builder.Configuration["IntegrationsGrpc:Address"]
        ?? "http://integrations-api:8081");
});
builder.Services.AddGrpcReflection();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (args.Contains("--migrate", StringComparer.Ordinal))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>().Database.MigrateAsync();
    return;
}

app.UseApiFoundation();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.MapGrpcReflectionService();
}

app.MapDefaultHealthEndpoints();
app.MapDirectionEndpoints();
app.MapAgentDefinitionEndpoints();
app.MapGrpcService<ServiceInfoGrpcService>()
    .RequireAuthorization(SecurityPolicyNames.AnyPlatformUser, SecurityPolicyNames.PasswordChanged);
app.MapGrpcService<AgentCatalogGrpcService>()
    .RequireAuthorization(SecurityPolicyNames.AnyPlatformUser, SecurityPolicyNames.PasswordChanged);
app.MapGet("/service-info", (IHostEnvironment environment) => Results.Ok(new
{
    service = environment.ApplicationName,
    version = "v1",
    environment = environment.EnvironmentName,
}))
.WithName("GetControlPlaneServiceInfo")
.RequireAuthorization(SecurityPolicyNames.AnyPlatformUser, SecurityPolicyNames.PasswordChanged);

app.Run();

public partial class Program;
