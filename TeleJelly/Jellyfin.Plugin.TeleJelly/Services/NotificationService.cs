using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Jellyfin.Plugin.TeleJelly.Classes;
using Jellyfin.Plugin.TeleJelly.Telegram;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Jellyfin.Plugin.TeleJelly.Services;

public interface INotificationService
{
    /// <summary>
    ///     Handles logic triggered when a library item's metadata or properties are updated.
    ///     This method processes updates to ensure notifications are sent if the metadata
    ///     is complete and removes associated pending notifications if applicable.
    /// </summary>
    /// <param name="sender">The source of the event, typically the library manager.</param>
    /// <param name="e">The event data containing details about the updated item.</param>
    void OnItemUpdated(object? sender, ItemChangeEventArgs e);

    /// <summary>
    ///     Handles the event when a new item is added to the library. This method checks the item's metadata
    ///     for completeness and, if complete, sends a notification using a Telegram bot integration.
    ///     If the metadata is incomplete, the item is added to a collection of pending notifications for further processing.
    /// </summary>
    /// <param name="sender">
    ///     The source of the event, typically the library manager that triggered the item addition event.
    /// </param>
    /// <param name="e">
    ///     An instance of <see cref="ItemChangeEventArgs" /> that contains information about the item
    ///     that was added, including its metadata and identifier.
    /// </param>
    void OnItemAdded(object? sender, ItemChangeEventArgs e);
}

/// <summary>
///     Provides functionality to handle notifications related to item updates and additions.
///     This service monitors changes to library items, checks the completeness of metadata,
///     and sends notifications using a Telegram bot integration. It also ensures that
///     notifications are managed effectively, including handling pending notifications and
///     timing out incomplete notifications.
/// </summary>
internal sealed class NotificationService : IDisposable, INotificationService
{
    private readonly TelegramBotClientWrapper _botClientWrapper;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<NotificationService> _logger;
    private readonly ConcurrentDictionary<Guid, DateTime> _pendingNotifications = new();
    private readonly IRequestService _requestService;
    private readonly Timer _timer;

    /// <summary>
    ///     Provides functionality to handle notifications related to item updates and additions.
    ///     This class is responsible for managing notifications, checking metadata completeness, and
    ///     handling timed-out notifications.
    /// </summary>
    public NotificationService(
        ILogger<NotificationService> logger,
        ILibraryManager libraryManager,
        TelegramBotClientWrapper botClientWrapper,
        IRequestService requestService)
    {
        _logger = logger;
        _botClientWrapper = botClientWrapper;
        _libraryManager = libraryManager;
        _requestService = requestService;
        _timer = new Timer(CheckForTimeouts, null, TimeSpan.Zero, TimeSpan.FromHours(1));
    }

    /// <summary>
    ///     Releases all resources used by the <see cref="NotificationService" />.
    ///     This method disposes of the internal timer and performs any necessary cleanup tasks.
    /// </summary>
    public void Dispose()
    {
        _timer.Dispose();
    }

    /// <summary>
    ///     Handles logic triggered when a library item's metadata or properties are updated.
    ///     This method processes updates to ensure notifications are sent if the metadata
    ///     is complete and removes associated pending notifications if applicable.
    /// </summary>
    /// <param name="sender">The source of the event, typically the library manager.</param>
    /// <param name="e">The event data containing details about the updated item.</param>
    public void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            OnItemUpdatedCore(sender, e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process updated item notification");
        }
    }

    private void OnItemUpdatedCore(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not (Movie or Series or Season or Episode))
        {
            return;
        }

        _logger.LogInformation("Item updated: {ItemType} - {ItemName}", e.Item.GetType().Name, e.Item.Name);

        if (IsMetadataComplete(e.Item) && _pendingNotifications.TryRemove(e.Item.Id, out _))
        {
            SendRichNotification(e.Item);
            RemoveRequestIfNeeded(e.Item);
        }
    }

    /// <summary>
    ///     Handles the event when a new item is added to the library. This method checks the item's metadata
    ///     for completeness and, if complete, sends a notification using a Telegram bot integration.
    ///     If the metadata is incomplete, the item is added to a collection of pending notifications for further processing.
    /// </summary>
    /// <param name="sender">
    ///     The source of the event, typically the library manager that triggered the item addition event.
    /// </param>
    /// <param name="e">
    ///     An instance of <see cref="ItemChangeEventArgs" /> that contains information about the item
    ///     that was added, including its metadata and identifier.
    /// </param>
    public void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            OnItemAddedCore(sender, e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process added item notification");
        }
    }

    private void OnItemAddedCore(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not (Movie or Series or Season or Episode))
        {
            return;
        }

        _logger.LogInformation("Item added: {ItemType} - {ItemName}", e.Item.GetType().Name, e.Item.Name);

        if (IsMetadataComplete(e.Item))
        {
            SendRichNotification(e.Item);
            RemoveRequestIfNeeded(e.Item);
        }
        else
        {
            _pendingNotifications.TryAdd(e.Item.Id, DateTime.UtcNow);
        }
    }

    private void CheckForTimeouts(object? state)
    {
        _logger.LogInformation("Checking for timed out notifications");

        foreach (var item in _pendingNotifications)
        {
            if (DateTime.UtcNow - item.Value <= TimeSpan.FromHours(24))
            {
                continue;
            }

            if (!_pendingNotifications.TryRemove(item.Key, out _))
            {
                continue;
            }

            try
            {
                var baseItem = _libraryManager.GetItemById(item.Key);
                if (baseItem != null)
                {
                    SendRichNotification(baseItem, true);
                    RemoveRequestIfNeeded(baseItem);
                }
            }
            catch (Exception ex)
            {
                // Timer exceptions must never escape onto the host's thread pool.
                _logger.LogError(ex, "Failed to process timed out notification for item {ItemId}", item.Key);
            }
        }
    }

    private void RemoveRequestIfNeeded(BaseItem item)
    {
        if (!IsMetadataComplete(item))
        {
            return;
        }

        var imdbId = item.GetProviderId(MetadataProvider.Imdb);
        if (string.IsNullOrEmpty(imdbId))
        {
            return;
        }

        try
        {
            _requestService.RemoveRequestAsync(imdbId, CancellationToken.None).Wait();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove request for item: {ItemType} - '{ItemName}'", item.GetType().Name, item.Name);
        }
    }

    private bool IsMetadataComplete(BaseItem item)
    {
        return !string.IsNullOrEmpty(item.GetProviderId(MetadataProvider.Imdb)) &&
               item.HasImage(ImageType.Primary);
    }

    private void SendRichNotification(BaseItem item, bool isTimeout = false)
    {
        var botClient = _botClientWrapper.Client;
        if (botClient == null)
        {
            _logger.LogInformation("Cannot send notification for: {ItemType} - '{ItemName}' because Bot-Client is null.", item.GetType().Name, item.Name);
            return;
        }

        var config = TeleJellyPlugin.Instance?.Configuration;
        if (config == null)
        {
            _logger.LogWarning("Cannot send notification because plugin configuration is unavailable.");
            return;
        }

        var notifyGroups = config.TelegramGroups
            .Where(g => g.TelegramGroupChat is { NotifyNewContent: true })
            .ToArray();

        if (notifyGroups.Length == 0)
        {
            _logger.LogInformation("Cannot send notification for: {ItemType} - '{ItemName}' because no group has notifications enabled.", item.GetType().Name, item.Name);
            return;
        }

        _logger.LogInformation("Sending rich notification for: {ItemType} - '{ItemName}' to {Amount} groups.", item.GetType().Name, item.Name, notifyGroups.Length);

        var imageUrl = item.HasImage(ImageType.Primary)
            ? item.GetImagePath(ImageType.Primary)
            : item.GetImagePath(ImageType.Backdrop);

        var message = new StringBuilder();

        // Escape all literal text for MarkdownV2
        if (isTimeout)
        {
            message.AppendLine(TelegramMarkdown.Escape("🎉 New content added (metadata might be incomplete 😅):"));
        }
        else
        {
            message.AppendLine(TelegramMarkdown.Escape("🎉 New content added 🎉"));
        }

        // Build the display text (name + year + type)
        var baseUrl = config.LoginBaseUrl;
        message.Append(item.GetTelegramHyperlink(baseUrl));

        var extraLink = item.GetExtraLink();
        if (extraLink != null)
        {
            message.Append(extraLink);
        }

        message.AppendLine();

        var audioLanguages = item.GetStreamLanguages(MediaStreamType.Audio);
        if (audioLanguages.Length > 0)
        {
            var audioLine = "Audio: " + string.Join(", ", audioLanguages);
            message.AppendLine(TelegramMarkdown.Escape(audioLine));
        }

        var subtitleLanguages = item.GetStreamLanguages(MediaStreamType.Subtitle);
        if (subtitleLanguages.Length > 0)
        {
            var subsLine = "Subtitles: " + string.Join(", ", subtitleLanguages);
            message.AppendLine(TelegramMarkdown.Escape(subsLine));
        }

        foreach (var notifyGroup in notifyGroups)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (string.IsNullOrWhiteSpace(imageUrl) || !File.Exists(imageUrl))
                {
                    botClient.SendMessage(
                        notifyGroup.TelegramGroupChat!.TelegramChatId,
                        message.ToString(),
                        parseMode: ParseMode.MarkdownV2,
                        cancellationToken: timeout.Token).GetAwaiter().GetResult();
                    continue;
                }

                using var fromFile = new FileStream(imageUrl, FileMode.Open, FileAccess.Read);

                // Observe completion/cancellation before disposing the upload stream.
                botClient.SendPhoto(
                    notifyGroup.TelegramGroupChat!.TelegramChatId,
                    showCaptionAboveMedia: true,
                    caption: message.ToString(),
                    photo: InputFile.FromStream(fromFile),
                    parseMode: ParseMode.MarkdownV2,
                    cancellationToken: timeout.Token
                ).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failed to send notification for '{ItemName}' to group '{Group}'", item.Name, notifyGroup.GroupName);
            }
        }
    }
}
