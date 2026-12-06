using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Showlist2026.Configuration;
using Showlist2026.Web.Services;
using Xunit;

namespace Showlist2026.Tests.Configuration;

/// <summary>
/// Mirrors Program.cs: services get IOptionsSnapshot passed as their IOptions argument, so a
/// configuration reload (the Settings page) reaches the next scope without a restart.
/// </summary>
public class LiveOptionsWiringTests
{
    [Fact]
    public void SnapshotPassedAsIOptions_PicksUpReloadedValues_InTheNextScope()
    {
        var values = new Dictionary<string, string?> { ["Notifications:Discord:WebhookUrl"] = "https://old" };
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.Configure<NotificationOptions>(config.GetSection("Notifications"));
        services.AddScoped<NotificationService>(sp => ActivatorUtilities.CreateInstance<NotificationService>(
            sp, (IOptions<NotificationOptions>)sp.GetRequiredService<IOptionsSnapshot<NotificationOptions>>()));
        services.AddScoped(sp => sp.GetRequiredService<IOptionsSnapshot<NotificationOptions>>().Value);
        using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<NotificationService>());
            Assert.Equal("https://old", scope.ServiceProvider.GetRequiredService<NotificationOptions>().Discord.WebhookUrl);
        }

        config["Notifications:Discord:WebhookUrl"] = "https://new";
        config.Reload();

        using (var scope = provider.CreateScope())
        {
            Assert.Equal("https://new", scope.ServiceProvider.GetRequiredService<NotificationOptions>().Discord.WebhookUrl);
        }
    }
}
