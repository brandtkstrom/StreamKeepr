using Microsoft.Extensions.Configuration;
using StreamKeepr.Configuration;

namespace StreamKeepr.Tests.Hosting;

public sealed class ChatOptionsConfigurationTests
{
    /// <summary>
    /// Every shipped <c>Chat</c> key binds to a setting, so a retired key (such as the chat
    /// file store's <c>BucketMinutes</c>, ADR-0014) cannot linger in the samples.
    /// </summary>
    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Mock.json")]
    public void Every_shipped_chat_setting_binds(string fileName)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(TestPaths.RepositoryRoot(), "src", "StreamKeepr", fileName))
            .Build();
        IConfigurationSection chat = configuration.GetSection(ChatOptions.SectionName);
        Assert.True(chat.Exists(), $"{fileName} ships a Chat section.");

        var options = new ChatOptions();
        chat.Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
    }
}
