using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Pirsa.Models;
using Pirsa.Services;
using Pirsa.ViewModels;

namespace Pirsa.Views;

/// <summary>
/// Live TV: browse channels from M3U playlists and live Stremio addon catalogs
/// (auto-detected tv/channel catalogs plus any custom catalog added manually).
/// Clicking a channel opens the player immediately.
/// </summary>
public sealed partial class LiveTvPage : Page
{
    private bool _navigated;
    private bool _syncingSourceBar;
    private int _addonRevision = -1;
    private int _liveTvRevision = -1;

    public LiveTvViewModel ViewModel { get; } = new(App.Addons, App.LiveTv);

    public LiveTvPage()
    {
        InitializeComponent();
        ViewModel.Sources.CollectionChanged += Sources_CollectionChanged;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        await App.LiveTv.EnsureLoadedAsync();
        await App.Addons.EnsureLoadedAsync();

        if (_navigated &&
            _addonRevision == App.Addons.Revision &&
            _liveTvRevision == App.LiveTv.Revision)
        {
            return;
        }

        _navigated = true;
        _addonRevision = App.Addons.Revision;
        _liveTvRevision = App.LiveTv.Revision;
        await ViewModel.InitializeAsync();
        SyncSourceBar();
    }

    private void Sources_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        SyncSourceBar();

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LiveTvViewModel.SelectedSource))
        {
            SyncSourceBar();
        }
    }

    private void SyncSourceBar()
    {
        _syncingSourceBar = true;
        try
        {
            SourceBar.Items.Clear();
            foreach (var source in ViewModel.Sources)
            {
                SourceBar.Items.Add(new SelectorBarItem
                {
                    Text = source.Title,
                    Tag = source,
                });
            }

            SourceBar.SelectedItem =
                SourceBar.Items.FirstOrDefault(item => ReferenceEquals(item.Tag, ViewModel.SelectedSource))
                ?? SourceBar.Items.FirstOrDefault();
        }
        finally
        {
            _syncingSourceBar = false;
        }
    }

    private void SourceBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSourceBar)
        {
            return;
        }

        if (sender.SelectedItem?.Tag is LiveTvSourceOption source)
        {
            ViewModel.SelectedSource = source;
        }
    }

    private void ChannelsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not LiveChannelItem channel)
        {
            return;
        }

        var list = ViewModel.Channels.ToList();
        var index = list.IndexOf(channel);
        if (index < 0)
        {
            index = list.FindIndex(item => item.Id.Equals(channel.Id, StringComparison.OrdinalIgnoreCase));
        }

        var request = PlaybackRequest.ForLiveChannel(
            channel,
            list,
            index,
            ViewModel.ActiveListTitle);

        Frame.Navigate(typeof(PlayerPage), request, new DrillInNavigationTransitionInfo());
    }

    private async void AddM3uQuick_Click(object sender, RoutedEventArgs e) =>
        await ShowManageSourcesDialogAsync(focusUrlInput: true);

    private async void Sources_Click(object sender, RoutedEventArgs e) =>
        await ShowManageSourcesDialogAsync(focusUrlInput: false);

    /// <summary>
    /// Contextual source manager: add/enable/remove M3U playlist URLs and
    /// choose which addon catalogs appear in Live TV, right where the user is.
    /// </summary>
    private async Task ShowManageSourcesDialogAsync(bool focusUrlInput)
    {
        await App.LiveTv.EnsureLoadedAsync();
        await App.Addons.EnsureLoadedAsync();
        await App.Addons.LoadManifestsAsync();

        var changed = false;
        var openAddonsAfter = false;

        var root = new StackPanel
        {
            Width = 520,
            Spacing = 20,
        };

        // ----------------------------------------------------- M3U playlists
        var m3uSection = new StackPanel { Spacing = 10 };
        m3uSection.Children.Add(new TextBlock
        {
            Text = "M3U playlists",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
        });
        m3uSection.Children.Add(new TextBlock
        {
            Text = "Paste an M3U or M3U8 playlist URL. Leave the name blank to derive it from the URL.",
            FontSize = 12,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
        });

        var urlBox = new TextBox
        {
            PlaceholderText = "https://example.com/channels.m3u",
        };
        var nameBox = new TextBox
        {
            PlaceholderText = "Name (optional)",
            Width = 170,
        };
        var addButton = new Button
        {
            Content = "Add",
            Style = Application.Current.Resources["AccentButtonStyle"] as Style,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        var addSpinner = new ProgressRing
        {
            Width = 18,
            Height = 18,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var inputGrid = new Grid { ColumnSpacing = 8 };
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(urlBox, 0);
        Grid.SetColumn(nameBox, 1);
        Grid.SetColumn(addButton, 2);
        Grid.SetColumn(addSpinner, 3);
        inputGrid.Children.Add(urlBox);
        inputGrid.Children.Add(nameBox);
        inputGrid.Children.Add(addButton);
        inputGrid.Children.Add(addSpinner);
        m3uSection.Children.Add(inputGrid);

        var m3uStatus = new InfoBar
        {
            IsClosable = true,
            IsOpen = false,
        };
        m3uSection.Children.Add(m3uStatus);

        var playlistsPanel = new StackPanel { Spacing = 8 };
        m3uSection.Children.Add(playlistsPanel);

        void RebuildPlaylistRows()
        {
            playlistsPanel.Children.Clear();

            if (App.LiveTv.Playlists.Count == 0)
            {
                playlistsPanel.Children.Add(new TextBlock
                {
                    Text = "No M3U playlists added yet.",
                    FontSize = 12,
                    Opacity = 0.6,
                });
                return;
            }

            foreach (var playlist in App.LiveTv.Playlists.ToList())
            {
                var rowBorder = new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Background = Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] as Brush,
                    BorderBrush = Application.Current.Resources["CardStrokeBrush"] as Brush,
                };

                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                textStack.Children.Add(new TextBlock
                {
                    Text = playlist.DisplayName,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                });
                textStack.Children.Add(new TextBlock
                {
                    Text = playlist.DetailLine,
                    FontSize = 11,
                    Opacity = 0.68,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                });

                var toggle = new ToggleSwitch
                {
                    IsOn = playlist.IsEnabled,
                    MinWidth = 0,
                    OnContent = "",
                    OffContent = "",
                    VerticalAlignment = VerticalAlignment.Center,
                };
                toggle.Toggled += async (_, _) =>
                {
                    if (toggle.IsOn == playlist.IsEnabled)
                    {
                        return;
                    }

                    await App.LiveTv.SetPlaylistEnabledAsync(playlist, toggle.IsOn);
                    changed = true;
                };

                var removeButton = new Button
                {
                    Width = 32,
                    Height = 32,
                    Padding = new Thickness(0),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 },
                };
                ToolTipService.SetToolTip(removeButton, "Remove playlist");
                removeButton.Click += async (_, _) =>
                {
                    await App.LiveTv.RemovePlaylistAsync(playlist);
                    changed = true;
                    RebuildPlaylistRows();
                };

                Grid.SetColumn(textStack, 0);
                Grid.SetColumn(toggle, 1);
                Grid.SetColumn(removeButton, 2);
                row.Children.Add(textStack);
                row.Children.Add(toggle);
                row.Children.Add(removeButton);
                rowBorder.Child = row;
                playlistsPanel.Children.Add(rowBorder);
            }
        }

        RebuildPlaylistRows();

        addButton.Click += async (_, _) =>
        {
            var rawUrl = urlBox.Text.Trim();
            if (rawUrl.Length == 0)
            {
                m3uStatus.Severity = InfoBarSeverity.Warning;
                m3uStatus.Title = "Enter a playlist URL";
                m3uStatus.Message = "Paste an http:// or https:// link to an M3U or M3U8 file.";
                m3uStatus.IsOpen = true;
                return;
            }

            addButton.IsEnabled = false;
            urlBox.IsEnabled = false;
            nameBox.IsEnabled = false;
            addSpinner.IsActive = true;
            addSpinner.Visibility = Visibility.Visible;
            m3uStatus.IsOpen = false;

            try
            {
                var displayName = string.IsNullOrWhiteSpace(nameBox.Text)
                    ? M3uParser.InferPlaylistName(rawUrl)
                    : nameBox.Text.Trim();

                // Verify and parse before saving so typos or dead URLs surface immediately.
                var previewKey = "preview";
                var fetched = await M3uParser.FetchAsync(rawUrl, previewKey, displayName);
                if (fetched.Count == 0)
                {
                    throw new StremioException("That URL loaded, but no playable channels were found in it.");
                }

                var added = await App.LiveTv.AddPlaylistAsync(rawUrl, displayName, fetched.Count);
                var rekeyed = fetched.Select((item, idx) => new LiveChannelItem
                {
                    Id = $"{added.SourceKey}|{idx + 1}",
                    Name = item.Name,
                    LogoUrl = item.LogoUrl,
                    Group = item.Group,
                    SourceName = added.DisplayName,
                    SourceKey = added.SourceKey,
                    Description = item.Description,
                    IsM3u = true,
                    StreamUrl = item.StreamUrl,
                    Headers = item.Headers,
                }).ToList();

                ViewModel.SeedPlaylistCache(added.SourceKey, rekeyed);
                changed = true;
                urlBox.Text = "";
                nameBox.Text = "";
                m3uStatus.Severity = InfoBarSeverity.Success;
                m3uStatus.Title = "Playlist added";
                m3uStatus.Message = fetched.Count == 1
                    ? $"{added.DisplayName} · 1 channel ready."
                    : $"{added.DisplayName} · {fetched.Count} channels ready.";
                m3uStatus.IsOpen = true;
                RebuildPlaylistRows();
            }
            catch (Exception exception)
            {
                m3uStatus.Severity = InfoBarSeverity.Error;
                m3uStatus.Title = "Couldn't add playlist";
                m3uStatus.Message = exception.Message;
                m3uStatus.IsOpen = true;
            }
            finally
            {
                addButton.IsEnabled = true;
                urlBox.IsEnabled = true;
                nameBox.IsEnabled = true;
                addSpinner.IsActive = false;
                addSpinner.Visibility = Visibility.Collapsed;
            }
        };

        root.Children.Add(m3uSection);

        // ----------------------------------------------------- Add-on catalogs
        var catalogSection = new StackPanel { Spacing = 10 };
        catalogSection.Children.Add(new TextBlock
        {
            Text = "Add-on catalogs",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
        });
        catalogSection.Children.Add(new TextBlock
        {
            Text = "Live TV catalogs are included automatically. Turn on any custom catalog that also streams live channels.",
            FontSize = 12,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
        });

        var addonGroups = new List<(AddonEntry Entry, List<AddonCatalog> Catalogs)>();
        foreach (var entry in App.Addons.EnabledEntries)
        {
            if (entry.Manifest?.SupportsCatalog != true)
            {
                continue;
            }

            var browsable = entry.Manifest.Catalogs
                .Where(c => c.IsBrowsable)
                .OrderByDescending(LiveTvStore.IsAutoLiveCatalog)
                .ToList();

            if (browsable.Count > 0)
            {
                addonGroups.Add((entry, browsable));
            }
        }

        if (addonGroups.Count == 0)
        {
            catalogSection.Children.Add(new TextBlock
            {
                Text = "None of your enabled add-ons expose browsable catalogs.",
                FontSize = 12,
                Opacity = 0.6,
            });
        }
        else
        {
            // Show addons that have native live catalogs first, then the rest.
            var orderedGroups = addonGroups
                .OrderByDescending(group => group.Catalogs.Any(LiveTvStore.IsAutoLiveCatalog))
                .ToList();

            foreach (var (entry, catalogs) in orderedGroups)
            {
                var card = new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Background = Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] as Brush,
                    BorderBrush = Application.Current.Resources["CardStrokeBrush"] as Brush,
                };

                var cardStack = new StackPanel { Spacing = 6 };
                cardStack.Children.Add(new TextBlock
                {
                    Text = entry.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                });

                foreach (var catalog in catalogs)
                {
                    var isAutoLive = LiveTvStore.IsAutoLiveCatalog(catalog);
                    var isIncluded = App.LiveTv.IsCatalogIncluded(entry, catalog);

                    var labelPanel = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    labelPanel.Children.Add(new TextBlock
                    {
                        Text = catalog.DisplayName,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                    });

                    var tagText = isAutoLive ? "Live TV" : catalog.Type;
                    var badge = new Border
                    {
                        Padding = new Thickness(6, 1, 6, 1),
                        CornerRadius = new CornerRadius(4),
                        VerticalAlignment = VerticalAlignment.Center,
                        Background = isAutoLive
                            ? Application.Current.Resources["BrandSubtleBrush"] as Brush
                            : Application.Current.Resources["SubtleFillColorSecondaryBrush"] as Brush,
                        Child = new TextBlock
                        {
                            Text = tagText,
                            FontSize = 10,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = isAutoLive
                                ? Application.Current.Resources["BrandPrimaryBrush"] as Brush
                                : Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush,
                        },
                    };
                    labelPanel.Children.Add(badge);

                    var checkbox = new CheckBox
                    {
                        IsChecked = isIncluded,
                        Content = labelPanel,
                        MinWidth = 0,
                    };

                    var capturedEntry = entry;
                    var capturedCatalog = catalog;
                    checkbox.Checked += async (_, _) =>
                    {
                        await App.LiveTv.SetCatalogIncludedAsync(capturedEntry, capturedCatalog, included: true);
                        changed = true;
                    };
                    checkbox.Unchecked += async (_, _) =>
                    {
                        await App.LiveTv.SetCatalogIncludedAsync(capturedEntry, capturedCatalog, included: false);
                        changed = true;
                    };

                    cardStack.Children.Add(checkbox);
                }

                card.Child = cardStack;
                catalogSection.Children.Add(card);
            }
        }

        ContentDialog? dialog = null;

        var manageAddonsLink = new HyperlinkButton
        {
            Content = "Manage add-ons in Settings",
            Padding = new Thickness(0, 4, 0, 0),
        };
        manageAddonsLink.Click += (_, _) =>
        {
            openAddonsAfter = true;
            dialog?.Hide();
        };
        catalogSection.Children.Add(manageAddonsLink);

        root.Children.Add(catalogSection);

        var scroll = new ScrollViewer
        {
            Content = root,
            MaxHeight = 520,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Live TV sources",
            Content = scroll,
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Close,
        };

        if (focusUrlInput)
        {
            dialog.Opened += (_, _) => urlBox.Focus(FocusState.Programmatic);
        }

        await dialog.ShowAsync();

        if (openAddonsAfter && App.Window is MainWindow shell)
        {
            shell.OpenAddonSettings();
            return;
        }

        if (changed)
        {
            _liveTvRevision = App.LiveTv.Revision;
            _addonRevision = App.Addons.Revision;
            await ViewModel.RefreshSourcesAsync();
            SyncSourceBar();
        }
    }
}
