using System.Collections.Concurrent;
using System.Reflection;
using Jellyfin.Plugin.TeleJelly.Services;
using Jellyfin.Plugin.TeleJelly.Telegram;
using Jellyfin.Plugin.TeleJelly.Telegram.Commands;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Telegram.Bot;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;

namespace Jellyfin.Plugin.TeleJelly.Tests;

[TestFixture]
public class NotificationServiceTests
{
    private Mock<ILibraryManager> _library = null!;
    private Mock<ILogger<NotificationService>> _logger = null!;
    private Mock<ITelegramBotClient> _bot = null!;
    private NotificationService _service = null!;
    private TeleJellyPlugin _plugin = null!;
    private readonly List<IRequest<Message>> _sent = [];

    [SetUp]
    public void SetUp()
    {
        _sent.Clear();
        _library = new Mock<ILibraryManager>();
        _bot = new Mock<ITelegramBotClient>();
        _bot.Setup(b => b.SendRequest(It.IsAny<IRequest<Message>>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<Message>, CancellationToken>((request, _) => _sent.Add(request))
            .ReturnsAsync(new Message());
        var wrapper = new TelegramBotClientWrapper();
        typeof(TelegramBotClientWrapper).GetProperty("Client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(wrapper, _bot.Object);
        var pathsMock = new Mock<IApplicationPaths>();
        pathsMock.SetReturnsDefault(Path.GetTempPath());
        var paths = pathsMock.Object;
        var requests = new RequestService(paths, NullLogger<RequestService>.Instance);
        _logger = new Mock<ILogger<NotificationService>>();
        _service = new NotificationService(_logger.Object, _library.Object, wrapper, requests);
        // Disable the real timer; invoke its callback deterministically with aged entries.
        ((Timer)Field(typeof(NotificationService), "_timer").GetValue(_service)!).Change(Timeout.Infinite, Timeout.Infinite);
        _plugin = new TeleJellyPlugin(NullLogger<TeleJellyPlugin>.Instance, paths,
            Mock.Of<IXmlSerializer>(), _library.Object, _service);
        Field(typeof(BasePlugin<PluginConfiguration>), "_configuration").SetValue(_plugin,
            new PluginConfiguration { TelegramGroups = [Group(1), Group(2)] });
    }

    [TearDown]
    public void TearDown()
    {
        _plugin?.Dispose();
        _service.Dispose();
    }

    [TestCase(null)]
    [TestCase("/nonexistent/telejelly-test-image.jpg")]
    public void TimeoutWithoutUsableImageSendsText(string? imagePath)
    {
        var item = NewMovie();
        if (imagePath != null)
        {
            item.ImageInfos = [new ItemImageInfo { Path = imagePath, Type = ImageType.Primary }];
        }

        Expire(item);
        Assert.DoesNotThrow(() => Invoke(_service, "CheckForTimeouts", null));
        Assert.That(_sent, Has.Count.EqualTo(2), string.Join("\n", _logger.Invocations.Select(i => i.Arguments[3])));
        Assert.That(_sent.All(r => r is SendMessageRequest), Is.True);
    }

    [Test]
    public void FailedDeliveryDoesNotStopOtherGroups()
    {
        _bot.Setup(b => b.SendRequest(It.IsAny<IRequest<Message>>(), It.IsAny<CancellationToken>()))
            .Returns<IRequest<Message>, CancellationToken>((request, _) =>
            {
                _sent.Add(request);
                return _sent.Count == 1
                    ? Task.FromException<Message>(new IOException("Simulated Telegram failure"))
                    : Task.FromResult(new Message());
            });
        Expire(NewMovie());
        Assert.DoesNotThrow(() => Invoke(_service, "CheckForTimeouts", null));
        Assert.That(_sent, Has.Count.EqualTo(2), string.Join("\n", _logger.Invocations.Select(i => i.Arguments[3])));
    }

    [Test]
    public void LibraryLookupFailureDoesNotStopOtherExpiredItems()
    {
        var failedId = Guid.NewGuid();
        Pending[failedId] = DateTime.UtcNow.AddDays(-2);
        _library.Setup(l => l.GetItemById(failedId)).Throws(new IOException("Simulated database failure"));
        Expire(NewMovie());
        Assert.DoesNotThrow(() => Invoke(_service, "CheckForTimeouts", null));
        Assert.That(_sent, Has.Count.EqualTo(2), string.Join("\n", _logger.Invocations.Select(i => i.Arguments[3])));
        Assert.That(Pending, Is.Empty);
    }

    [Test]
    public void LibraryEventFailuresAreContained()
    {
        var item = NewMovie();
        item.ProviderIds["Imdb"] = "tt1234567";
        item.ImageInfos = [new ItemImageInfo { Path = "/nonexistent/image.jpg", Type = ImageType.Primary }];
        Mock.Get(item).Setup(m => m.GetMediaStreams()).Throws(new IOException("Simulated metadata failure"));

        Assert.DoesNotThrow(() => _service.OnItemAdded(null, new ItemChangeEventArgs { Item = item }));
        Expire(item);
        Assert.DoesNotThrow(() => _service.OnItemUpdated(null, new ItemChangeEventArgs { Item = item }));
        Assert.That(_logger.Invocations.Count(i => i.Arguments[3] is IOException), Is.EqualTo(2));
    }

    [Test]
    public void PhotoStreamStaysOpenUntilUploadCompletes()
    {
        var path = Path.GetTempFileName();
        var streams = new List<Stream>();
        try
        {
            _bot.Setup(b => b.SendRequest(It.IsAny<IRequest<Message>>(), It.IsAny<CancellationToken>()))
                .Returns<IRequest<Message>, CancellationToken>(async (request, token) =>
                {
                    var stream = ((InputFileStream)((SendPhotoRequest)request).Photo).Content;
                    streams.Add(stream);
                    Assert.That(token.CanBeCanceled, Is.True);
                    await Task.Delay(10, token);
                    Assert.That(stream.CanRead, Is.True);
                    return new Message();
                });
            var item = NewMovie();
            item.ImageInfos = [new ItemImageInfo { Path = path, Type = ImageType.Primary }];
            Expire(item);
            Invoke(_service, "CheckForTimeouts", null);
            Assert.That(streams, Has.Count.EqualTo(2));
            Assert.That(streams.All(s => !s.CanRead), Is.True);
            Assert.That(_logger.Invocations.Any(i => i.Arguments[3] is Exception), Is.False);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task BotReconfigurationKeepsInactivityTimerAndContainsFailures()
    {
        var commands = Mock.Of<ICommandProvider>(p => p.GetCommands() == Array.Empty<ICommandBase>());
        using var background = new TelegramBackgroundService(Mock.Of<IServiceProvider>(),
            NullLogger<TelegramBackgroundService>.Instance, new TelegramBotClientWrapper(), commands);
        await background.StartAsync(CancellationToken.None);
        var timer = Field(typeof(TelegramBackgroundService), "_inactivityTimer").GetValue(background);
        Assert.That(timer, Is.Not.Null);
        Assert.DoesNotThrow(() => Invoke(background, "ConfigureBot", new PluginConfiguration { BotToken = null! }));
        Assert.That(Field(typeof(TelegramBackgroundService), "_inactivityTimer").GetValue(background), Is.SameAs(timer));
        Assert.DoesNotThrow(() => Invoke(background, "ConfigureBot", null));
        Assert.DoesNotThrow(() => Invoke(background, "CheckForInactivity", null));
        await background.StopAsync(CancellationToken.None);
        Assert.That(Field(typeof(TelegramBackgroundService), "_inactivityTimer").GetValue(background), Is.Null);
    }

    private ConcurrentDictionary<Guid, DateTime> Pending =>
        (ConcurrentDictionary<Guid, DateTime>)Field(typeof(NotificationService), "_pendingNotifications").GetValue(_service)!;

    private void Expire(Movie item)
    {
        Pending[item.Id] = DateTime.UtcNow.AddDays(-2);
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
    }

    private static Movie NewMovie()
    {
        var movie = new Mock<Movie> { CallBase = true };
        movie.Setup(m => m.GetMediaStreams()).Returns(Array.Empty<MediaStream>());
        movie.Object.Id = Guid.NewGuid();
        movie.Object.Name = "Test movie";
        return movie.Object;
    }

    private static TelegramGroup Group(long id) => new() { GroupName = $"group{id}", TelegramGroupChat = new TelegramGroupChat { TelegramChatId = id } };
    private static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static object? Invoke(object target, string name, object? argument) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, [argument]);
}
