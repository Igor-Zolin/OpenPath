using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    private static readonly IReadOnlyDictionary<string, (string English, string Russian)> WindowsText =
        new Dictionary<string, (string English, string Russian)>(StringComparer.Ordinal)
        {
            ["CheckUpdates"] = ("Check for updates", "Проверить обновления"),
            ["CheckingUpdates"] = ("Checking GitHub Releases…", "Проверяем выпуски на GitHub…"),
            ["NoPublicRelease"] = ("No public release is available yet.", "Публичный выпуск пока недоступен."),
            ["UpToDate"] = ("You have the latest version.", "У вас актуальная версия."),
            ["UpdateAvailable"] = ("OpenPath {0} is available.", "Доступна версия OpenPath {0}."),
            ["RequireAdmin"] = ("Always start as administrator", "Всегда запускать от имени администратора"),
            ["StartAtSignIn"] = ("Start at sign-in", "Запускать при входе в систему"),
            ["StartInTray"] = ("Start in the system tray", "Запускать в трее"),
            ["DownloadSetup"] = ("Install update", "Установить обновление"),
            ["ConfirmInstall"] = ("OpenPath will download the installer, disconnect any active tunnel and restart.", "OpenPath скачает установщик, отключит активный туннель и перезапустится."),
            ["ConfirmPortable"] = ("Download the new portable executable in your browser?", "Скачать новый портативный EXE в браузере?"),
            ["DownloadingUpdate"] = ("Downloading and verifying the installer…", "Загрузка и проверка установщика…"),
            ["InstallFailed"] = ("Could not install the update. Try again.", "Не удалось установить обновление. Попробуйте ещё раз."),
            ["DownloadPortable"] = ("Download portable EXE", "Скачать портативный EXE"),
            ["UpdateCheckFailed"] = ("Could not check for updates. Try again later.", "Не удалось проверить обновления. Попробуйте позже."),
            ["Connection"] = ("Connection", "Подключение"),
            ["ConnectionStatus"] = ("Connection status", "Состояние подключения"),
            ["Tunneling"] = ("Tunneling", "Туннелирование"),
            ["AutoServer"] = ("Auto: select the lowest-latency server", "Авто: выбирать сервер с наименьшей задержкой"),
            ["Fallback"] = ("Fallback: switch servers if the connection fails", "Резерв: переключать сервер при потере связи"),
            ["AutoMeasuring"] = ("Finding the fastest available server…", "Поиск доступного сервера с наименьшей задержкой…"),
            ["FallbackSwitching"] = ("Switching to {0}", "Переключение на «{0}»"),
            ["FallbackExhausted"] = ("No other related server is available to switch to.", "Больше нет связанных серверов для переключения."),
            ["AutoSelected"] = ("Auto: connecting to {0} ({1} ms)", "Авто: подключение к «{0}» ({1} мс)"),
            ["AutoNoServers"] = ("No server answered the latency probe; using the selected profile.", "Ни один сервер не ответил на проверку задержки — используется выбранный профиль."),
            ["RoundBalance"] = ("Connect with round-robin balancing", "Подключиться с балансировкой по очереди"),
            ["BalanceNeedsServers"] = ("Balancing requires at least two compatible VLESS servers.", "Для балансировки нужны как минимум два совместимых сервера VLESS."),
            ["FragmentationTitle"] = ("TLS fragmentation", "Фрагментация TLS"),
            ["ConfigureFragmentation"] = ("Configure fragmentation", "Настроить фрагментацию"),
            ["FragmentationHelp"] = ("Applies to matching TLS destinations in sing-box TUN and system proxy modes on the next connection. Use one domain rule per line.",
                "Применяется к TLS-трафику выбранных доменов в режимах sing-box TUN и системного прокси при следующем подключении. Указывайте по одному правилу на строку."),
            ["FragmentationMode"] = ("Fragmentation mode", "Режим фрагментации"),
            ["FragmentationOff"] = ("Off", "Выключена"),
            ["FragmentationRecords"] = ("TLS records", "Записи TLS"),
            ["FragmentationTcp"] = ("TCP segments", "Сегменты TCP"),
            ["FragmentationEnabled"] = ("{0} · domain rules: {1}", "{0} · правил доменов: {1}"),
            ["FragmentationDomains"] = ("Destination domains", "Домены назначения"),
            ["FragmentationDelay"] = ("Fallback delay (ms, optional)", "Резервная задержка (мс, необязательно)"),
            ["FragmentationDelayInvalid"] = ("Enter a positive whole number of milliseconds.", "Введите целое положительное число миллисекунд."),
            ["SearchAddedApplications"] = ("Search added applications", "Поиск по добавленным приложениям"),
            ["SearchAddedAddresses"] = ("Search added addresses", "Поиск по добавленным адресам"),
            ["ClearSearch"] = ("Clear search", "Очистить поиск"),
            ["BackToTunneling"] = ("Back to tunneling", "Назад к туннелированию"),
            ["RoutingRulesTitle"] = ("Routing rules", "Правила маршрутизации"),
            ["TunnelAll"] = ("Tunnel everything except exclusions", "Через VPN всё, кроме исключений"),
            ["TunnelSelected"] = ("Tunnel only selected traffic", "Через VPN только выбранное"),
            ["TunnelAllHelp"] = ("Routing rules take priority. Excluded traffic goes directly.", "Исключения идут напрямую. Правила маршрутизации имеют приоритет."),
            ["TunnelEmptyHelp"] = ("Nothing selected. Traffic goes directly unless a routing rule overrides it.", "Список пуст. Весь трафик идёт напрямую, если в правилах маршрутизации не указано иное."),
            ["TunnelSelectedHelp"] = ("Selected entries: {0}. Other traffic goes directly. Routing rules take priority.", "Выбрано записей: {0}. Остальной трафик идёт напрямую. Правила маршрутизации имеют приоритет."),
            ["ChooseTunnelTraffic"] = ("Choose apps and addresses", "Выбрать приложения и адреса"),
            ["TunnelSelectionTitle"] = ("Through VPN only", "Через VPN только выбранное"),
            ["TunnelSelectionHelp"] = ("Matching any entry sends traffic through the tunnel. This list is separate from exclusions.", "Достаточно совпадения с любым пунктом списка, чтобы отправить трафик через VPN. Исключения хранятся отдельно."),
            ["TunnelExport"] = ("Export list", "Экспортировать список"),
            ["TunnelInvalidOption"] = ("A TUN option cannot be used as a selection.", "Параметр strict-route нельзя добавить в список приложений и адресов."),
            ["SelectedRulesNone"] = ("No rules. VLESS TUN uses the selected list.", "Правил нет. В VLESS TUN действует список выбранных приложений и адресов."),
            ["SelectedRulesHelp"] = ("The first matching enabled rule wins. In VLESS TUN, unmatched traffic uses the selection list and otherwise goes directly.", "Правила проверяются сверху вниз. Действует первое совпавшее включённое правило. Если совпадений нет, в VLESS TUN через VPN идёт только выбранное."),
            ["ManageRoutingRules"] = ("Manage rules", "Управление правилами"),
            ["RoutingRulesNone"] = ("No rules. Traffic follows the exclusions and the default route of the profile.",
                "Правил нет. Трафик идёт по исключениям и маршруту профиля по умолчанию."),
            ["RoutingRulesSummary"] = ("Enabled rules: {0} of {1}", "Включено правил: {0} из {1}"),
            ["RoutingRulesBroken"] = ("need attention: {0}", "требуют внимания: {0}"),
            ["RoutingRulesHelp"] = ("Rules are checked from top to bottom, before the exclusions. The first enabled rule that matches decides where the connection goes; everything else follows the exclusions and then the profile.",
                "Правила проверяются сверху вниз, раньше исключений. Маршрут задаёт первое подошедшее включённое правило; остальной трафик идёт по исключениям, затем по профилю."),
            ["RoutingModeLimits"] = ("Where rules work:\n• VLESS TUN — all traffic that Windows sends into the tunnel. The directly connected local network and localhost never enter it.\n• VLESS system proxy — only applications that use the Windows proxy settings. IP rules match only connections made by IP address, and exclusions are not used.\n• SSH (SOCKS, tun2socks) and AmneziaWG — rules are not applied.",
                "Где работают правила:\n• VLESS TUN — весь трафик, который Windows отправляет в туннель. Напрямую подключённая локальная сеть и localhost в него не попадают.\n• Системный прокси VLESS — только приложения, использующие настройки прокси Windows. Правила по IP срабатывают лишь при подключении по IP-адресу, исключения не применяются.\n• SSH (SOCKS, tun2socks) и AmneziaWG — правила не применяются."),
            ["RoutingModeUnsupported"] = ("The selected profile uses {0}, so these rules will not be applied to it.",
                "Выбранный профиль использует {0}, поэтому эти правила к нему не применяются."),
            ["RoutingRulesEmpty"] = ("No rules yet. Add one to send matching traffic directly, through the tunnel, through another server, or to block it.",
                "Правил пока нет. Добавьте правило, чтобы направить подходящий трафик напрямую, через туннель, через другой сервер или заблокировать его."),
            ["RoutingAddRule"] = ("Add rule", "Добавить правило"),
            ["RoutingNewRule"] = ("New rule", "Новое правило"),
            ["RoutingEditRule"] = ("Edit rule", "Изменение правила"),
            ["RoutingApplyRule"] = ("Apply rule", "Применить правило"),
            ["RoutingBackToList"] = ("Back to list", "К списку"),
            ["RoutingExport"] = ("Export", "Экспортировать"),
            ["RoutingRuleName"] = ("Rule name", "Название правила"),
            ["RoutingRuleEnabled"] = ("Rule enabled", "Правило включено"),
            ["RoutingMoveUp"] = ("Move up", "Выше"),
            ["RoutingMoveDown"] = ("Move down", "Ниже"),
            ["RoutingAction"] = ("Action", "Действие"),
            ["RoutingActionDirect"] = ("Direct connection", "Напрямую"),
            ["RoutingActionProxy"] = ("Current tunnel", "Текущий туннель"),
            ["RoutingActionBlock"] = ("Block", "Блокировать"),
            ["RoutingActionOutbound"] = ("Chosen VLESS server or group", "Выбранный сервер или группа VLESS"),
            ["RoutingActionHelp"] = ("Block applies exactly as written. Tunnel and server rules leave private and local addresses alone unless the rule itself lists a private IP range or the local networks list.",
                "Блокировка действует строго по условиям. Правила «туннель» и «сервер» не затрагивают частные и локальные адреса, пока в самом правиле не указан частный диапазон IP или список локальных сетей."),
            ["RoutingTarget"] = ("Server or group", "Сервер или группа"),
            ["RoutingTargetGroup"] = ("Group {0} · fastest server", "Группа {0} · самый быстрый сервер"),
            ["RoutingTargetGroupName"] = ("subscription group", "группа подписки"),
            ["RoutingTargetUnavailable"] = ("Unavailable: {0}", "Недоступно: {0}"),
            ["RoutingTargetRequired"] = ("Choose an available VLESS server or group for this rule.", "Выберите доступный сервер или группу VLESS для этого правила."),
            ["RoutingTargetMissing"] = ("Rule '{0}' sends traffic to a server or group that is no longer available ({1}). Edit or disable the rule. The connection was not started, so this traffic cannot leave by another route.",
                "Правило «{0}» направляет трафик на сервер или группу, которых больше нет ({1}). Измените или отключите правило. Подключение не запущено, чтобы этот трафик не ушёл другим маршрутом."),
            ["RoutingMatch"] = ("How conditions combine", "Как сочетаются условия"),
            ["RoutingMatchAll"] = ("Every condition group must match", "Должна совпасть каждая группа условий"),
            ["RoutingMatchAny"] = ("Any single condition is enough", "Достаточно любого условия"),
            ["RoutingMatchAllShort"] = ("all groups", "все группы"),
            ["RoutingMatchAnyShort"] = ("any condition", "любое условие"),
            ["RoutingGroupingHelp"] = ("Conditions fall into four groups: destination (domains, IP ranges, built-in lists), application, port and protocol. Values inside one group are alternatives. This setting decides whether every used group must match or one matching value is enough.",
                "Условия делятся на четыре группы: назначение (домены, диапазоны IP, встроенные списки), приложение, порт и протокол. Значения внутри одной группы — альтернативы. Эта настройка определяет, должны ли совпасть все использованные группы или достаточно одного значения."),
            ["RoutingConditions"] = ("Conditions", "Условия"),
            ["RoutingConditionType"] = ("Condition type", "Тип условия"),
            ["ChooseProcess"] = ("Select a suggestion or enter the full .exe name.", "Выберите приложение из подсказок или введите полное имя файла с расширением .exe."),
            ["RoutingPickerError"] = ("Could not select an application (0x{0:X8}). Try application search.", "Не удалось выбрать файл (код 0x{0:X8}). Воспользуйтесь поиском приложений."),
            ["RoutingConditionValue"] = ("Value", "Значение"),
            ["RoutingAddCondition"] = ("Add condition", "Добавить условие"),
            ["RoutingKind_domain_suffix"] = ("Domain and subdomains", "Домен и поддомены"),
            ["RoutingKind_domain"] = ("Exact domain", "Точный домен"),
            ["RoutingKind_domain_keyword"] = ("Domain keyword", "Ключевое слово в домене"),
            ["RoutingKind_domain_regex"] = ("Domain regular expression", "Регулярное выражение домена"),
            ["RoutingKind_ip_cidr"] = ("IP address or CIDR", "IP-адрес или CIDR"),
            ["RoutingKind_process_name"] = ("Application (.exe)", "Приложение (.exe)"),
            ["RoutingKind_port"] = ("Destination port or range", "Порт назначения или диапазон"),
            ["RoutingKind_network"] = ("Protocol", "Протокол"),
            ["RoutingKind_preset"] = ("Built-in list", "Встроенный список"),
            ["RoutingNameRequired"] = ("Enter a name for the rule.", "Введите название правила."),
            ["RoutingConditionRequired"] = ("Add at least one condition.", "Добавьте хотя бы одно условие."),
            ["RoutingRulesNotApplied"] = ("Routing rules are not applied: SSH and AmneziaWG connections do not use sing-box.",
                "Правила маршрутизации не применяются: подключения SSH и AmneziaWG не используют sing-box."),
            ["RoutingApplyNextConnection"] = ("Routing rules saved. They take effect on the next connection.",
                "Правила маршрутизации сохранены. Они начнут действовать при следующем подключении."),
            ["ReplacementVlessKey"] = ("New VLESS key (optional)", "Новый ключ VLESS (необязательно)"),
            ["ReplacementVlessKeyHelp"] = ("Paste a VLESS link to rebuild both configurations for this profile.", "Вставьте ссылку VLESS, чтобы пересоздать обе конфигурации этого профиля."),
            ["SharedVlessFields"] = ("Edits to these connection settings apply to the TUN and Proxy configurations attached to this profile.",
                "Изменённые параметры подключения применяются к конфигурациям TUN и Proxy, привязанным к этому профилю."),
            ["VlessFieldsUnavailable"] = ("The VLESS connection settings could not be read. Choose a configuration file or replace the VLESS key.",
                "Не удалось прочитать параметры подключения VLESS. Выберите файл конфигурации или замените ключ VLESS."),
            ["VlessFilesAndKey"] = ("Configuration files and key replacement", "Файлы конфигурации и замена ключа"),
            ["VlessServerPort"] = ("Server port", "Порт сервера"),
            ["VlessSecurity"] = ("Connection security", "Защита соединения"),
            ["VlessSecurityNone"] = ("None", "Без TLS"),
            ["VlessFingerprint"] = ("uTLS fingerprint", "Отпечаток uTLS"),
            ["VlessPublicKey"] = ("REALITY public key", "Публичный ключ REALITY"),
            ["VlessUuidInvalid"] = ("Enter a valid UUID.", "Укажите корректный UUID."),
            ["VlessPublicKeyRequired"] = ("Enter the REALITY public key.", "Укажите публичный ключ REALITY."),
            ["SshUnavailable"] = ("OpenSSH is unavailable. Check SSH or choose the executable in the profile.", "OpenSSH недоступен. Проверьте SSH или укажите исполняемый файл в профиле."),
            ["Tun2SocksUnavailable"] = ("Install tun2socks from Settings or choose its executable in the profile.", "Установите tun2socks в настройках или укажите исполняемый файл в профиле."),
            ["ChooseInterface"] = ("Choose", "Выбрать"),
            ["InterfaceAutomatic"] = ("Automatic", "Автоматически"),
            ["InterfaceNoGateway"] = ("no gateway", "без шлюза"),
            ["InterfaceNoneFound"] = ("No connected IPv4 adapters found", "Подключённые адаптеры IPv4 не найдены"),
            ["GatewayAuto"] = ("Detected automatically and checked again at each connection. Enter another address to pin it.",
                "Определён автоматически и уточняется при каждом подключении. Чтобы закрепить шлюз, введите другой адрес."),
            ["GatewayPinned"] = ("Pinned: this address is used as entered, even if the network changes.",
                "Закреплён: адрес используется как введён, даже если сеть изменится."),
            ["GatewayMissing"] = ("'{0}' has no IPv4 gateway right now: the interface is disconnected or has no gateway. It will be detected when connecting, or enter it manually.",
                "У интерфейса «{0}» сейчас нет шлюза IPv4: он отключён или работает без шлюза. Шлюз будет определён при подключении; можно указать его вручную."),
            ["GatewayNoAdapter"] = ("No connected adapter with an IPv4 gateway was found. It will be detected when connecting, or enter it manually.",
                "Подключённый адаптер со шлюзом IPv4 не найден. Шлюз будет определён при подключении; можно указать его вручную."),
            ["DetectedPathNote"] = ("Found automatically. While this path is unchanged, OpenPath picks the current file at each connection. Choose another file to pin it.",
                "Найден автоматически. Пока путь не изменён, OpenPath выбирает актуальный файл при каждом подключении. Чтобы закрепить путь, укажите другой файл."),
            ["PrimaryInterfaceUnavailable"] = ("The network interface '{0}' is not connected. Connect it or choose another interface in the profile.",
                "Сетевой интерфейс «{0}» не подключён. Подключите его или выберите другой интерфейс в профиле."),
            ["PrimaryGatewayUnavailable"] = ("The network interface '{0}' has no IPv4 gateway. Enter the gateway in the profile.",
                "У сетевого интерфейса «{0}» нет шлюза IPv4. Укажите шлюз в профиле."),
            ["PrimaryAdapterMissing"] = ("No connected network adapter with an IPv4 gateway was found. Check the network connection or set the interface and gateway in the profile.",
                "Подключённый сетевой адаптер со шлюзом IPv4 не найден. Проверьте подключение к сети или укажите интерфейс и шлюз в профиле."),
            ["PrimaryRouteSelected"] = ("Primary route: {0} via {1}", "Основной маршрут: {0} через {1}"),
            ["RoutingMode"] = ("Routing mode", "Режим маршрутизации"),
            ["Latency"] = ("Latency", "Задержка"),
            ["TestLatency"] = ("Test latency", "Проверить задержку"),
            ["PeerPingResult"] = ("ICMP · {0} ms", "ICMP · {0} мс"),
            ["PeerPingFailed"] = ("No ICMP reply", "Нет ответа ICMP"),
            ["ConnectionLost"] = ("Connection lost", "Соединение потеряно"),
            ["CheckingConnection"] = ("Checking connection…", "Проверка соединения…"),
            ["PingAllComplete"] = ("Profile latency checks complete.", "Проверка задержки профилей завершена."),
            ["LatencyProgress"] = ("Testing latency for {0} of {1} profiles…", "Проверка задержки профилей: {0} из {1}…"),
            ["AddManually"] = ("Add manually", "Добавить вручную"),
            ["Clipboard"] = ("Clipboard", "Буфер обмена"),
            ["ClipboardEmpty"] = ("The clipboard contains no configuration text.", "В буфере обмена нет текста конфигурации."),
            ["ClipboardUnknown"] = ("Unrecognized profile. Copy a VLESS key, a subscription URL, an AmneziaWG key or configuration, or an OpenSSH configuration.", "Формат не распознан. Скопируйте ключ VLESS, ссылку подписки, ключ или конфигурацию AmneziaWG либо конфигурацию OpenSSH."),
            ["ProfileProtocol"] = ("Protocol", "Протокол"),
            ["SshConfigMissing"] = ("Select an existing SSH configuration file.", "Выберите существующий файл конфигурации SSH."),
            ["EntryMethod"] = ("Entry method", "Способ добавления"),
            ["ManualEntry"] = ("Enter manually", "Ввести вручную"),
            ["KeyOrSubscription"] = ("Key or subscription", "Ключ или подписка"),
            ["AddProfile"] = ("Add profile", "Добавить профиль"),
            ["Import"] = ("Import", "Импортировать"),
            ["DeleteSubscription"] = ("Delete subscription", "Удалить подписку"),
            ["DeleteSubscriptionQuestion"] = ("Delete subscription '{0}' and the profiles imported from it? Manually added profiles and other subscriptions are kept.",
                "Удалить подписку «{0}» и импортированные из неё профили? Ручные профили и другие подписки сохранятся."),
            ["SubscriptionInUse"] = ("Disconnect from this subscription's profile before deleting it.",
                "Отключитесь от профиля этой подписки перед её удалением."),
            ["SubscriptionDeleted"] = ("Deleted subscription '{0}'.", "Подписка «{0}» удалена."),
            ["Edit"] = ("Edit", "Изменить"),
            ["Save"] = ("Save", "Сохранить"),
            ["NoProfiles"] = ("No profiles yet.", "Пока нет профилей."),
            ["AdvancedSettings"] = ("Advanced settings", "Расширенные параметры"),
            ["ClearSavedPassword"] = ("Clear saved password", "Удалить сохранённый пароль"),
            ["ProfileFieldRequired"] = ("Enter a value for {0}.", "Заполните поле «{0}»."),
            ["ProfilePortInvalid"] = ("Enter a value between 1 and 65535 for {0}.", "Укажите значение от 1 до 65535 в поле «{0}»."),
            ["ProfileNameExists"] = ("A profile named '{0}' already exists.", "Профиль «{0}» уже существует."),
            ["VlessConfigRequired"] = ("Choose at least one sing-box configuration file.", "Укажите хотя бы один файл конфигурации sing-box."),
            ["LocalProxyPort"] = ("Local proxy port", "Локальный порт прокси"),
            ["SshProfilesImported"] = ("Imported SSH profiles: {0}.", "Импортировано профилей SSH: {0}."),
            ["NoSshProfilesFound"] = ("The file contains no SSH host profiles.", "В файле нет профилей SSH."),
            ["AppearanceSection"] = ("Appearance", "Внешний вид"),
            ["ApplicationSection"] = ("Application", "Приложение"),
            ["RoutingSection"] = ("VLESS TUN routing", "Маршрутизация VLESS TUN"),
            ["Theme"] = ("Theme", "Тема"),
            ["UseSystemTheme"] = ("Use system setting", "Как в системе"),
            ["SocksMode"] = ("SOCKS (SSH -D)", "SOCKS (SSH -D)"),
            ["SystemProxyMode"] = ("System proxy", "Системный прокси"),
            ["OperationCanceled"] = ("Operation canceled.", "Операция отменена."),
            ["ExecutableUnavailable"] = ("Could not determine the path to the application.", "Не удалось определить путь к приложению."),
            ["MissingSshProfile"] = ("Select an SSH profile first.", "Сначала выберите профиль SSH."),
            ["MissingVlessProfile"] = ("Select a VLESS profile first.", "Сначала выберите профиль VLESS."),
            ["MissingTunConfig"] = ("Choose a TUN configuration file for this profile.", "Выберите файл конфигурации TUN для этого профиля."),
            ["MissingProxyConfig"] = ("Choose a system proxy configuration file for this profile.", "Выберите файл конфигурации системного прокси для этого профиля."),
            ["RunningWithoutElevation"] = ("OpenPath is running without administrator privileges.", "OpenPath запущен без прав администратора."),
            ["ElevationRequired"] = ("Restart OpenPath as administrator to use this feature.", "Для этой функции перезапустите OpenPath от имени администратора."),
            ["TunnelEnded"] = ("The tunnel ended with exit code {0}.", "Туннель завершился с кодом {0}."),
            ["SingBoxUnavailable"] = ("Install sing-box from Settings or choose an executable for this profile.", "Установите sing-box в настройках или укажите исполняемый файл в профиле."),
            ["UnresolvedIpv4"] = ("The SSH host {0} has no IPv4 address.", "У сервера SSH {0} нет адреса IPv4."),
            ["DependenciesReady"] = ("Dependencies are ready.", "Зависимости готовы к работе."),
            ["InstallingDependencies"] = ("Installing dependencies…", "Установка зависимостей…"),
            ["RepairQuestion"] = (
                "Remove the tun2socks Wintun network adapters? This can interrupt connections that use these adapters.",
                "Удалить сетевые адаптеры Wintun для tun2socks? Это может прервать подключения, которые используют эти адаптеры.")
        };

    private void ApplyLanguage()
    {
        UiText.Language = profiles.Language == "Russian" ? UiLanguage.Russian : UiLanguage.English;
        Title = "OpenPath";

        HomeNav.Content = L("Home");
        LogsNav.Content = L("Logs");
        TunnelingNav.Content = L("Tunneling");
        SettingsNav.Content = L("Settings");

        HomeTitle.Text = L("Connection");
        ConnectionLabel.Text = L("ConnectionStatus");
        AutomationProperties.SetName(ModeCombo, L("RoutingMode"));
        ToolTipService.SetToolTip(ModeCombo, L("RoutingMode"));
        ModeCombo.PlaceholderText = L("NoProfile");
        PingLabel.Text = L("Latency");
        PingButton.Content = L("TestLatency");

        ProfilesTitle.Text = L("Profiles");
        ProfilesEmptyText.Text = L("NoProfiles");
        AddProfileButton.Content = L("AddProfile");
        ManualProfileItem.Text = L("AddManually");
        ClipboardProfileItem.Text = L("Clipboard");

        LogsTitle.Text = L("Logs");
        ClearLogsButton.Content = L("ClearLogs");
        UpdateLogToggleLabel();
        TunnelingTitle.Text = L("Tunneling");
        AutoServerSwitch.Header = L("AutoServer");
        FallbackSwitch.Header = L("Fallback");
        SettingsTitle.Text = L("Settings");
        AppearanceLabel.Text = L("AppearanceSection");
        ThemeLabel.Text = L("Theme");
        SystemThemeItem.Content = L("UseSystemTheme");
        LightThemeItem.Content = L("Light");
        DarkThemeItem.Content = L("Dark");
        LanguageLabel.Text = L("Language");
        BehaviorLabel.Text = L("ApplicationSection");
        AppVersionLabel.Text = $"OpenPath {CurrentVersion}";
        CheckUpdatesButton.Content = L("CheckUpdates");
        RequireAdminSwitch.Header = L("RequireAdmin");
        StartAtSignInSwitch.Header = L("StartAtSignIn");
        StartInTrayCheck.Content = L("StartInTray");
        if (availableRelease != null) DisplayAvailableRelease();
        CloseBehaviorLabel.Text = L("CloseBehavior");
        AskCloseItem.Content = L("AskEveryTime");
        TrayCloseItem.Content = L("MinimizeToTray");
        ExitCloseItem.Content = L("ExitApplication");
        RoutingLabel.Text = L("RoutingSection");
        TunnelSelectedSwitch.OffContent = L("TunnelAll");
        TunnelSelectedSwitch.OnContent = L("TunnelSelected");
        AutomationProperties.SetName(TunnelSelectedSwitch, L("TunnelSelected"));
        UpdateTunnelSelection();
        RoutingRulesLabel.Text = L("RoutingRulesTitle");
        RoutingRulesButton.Content = L("ManageRoutingRules");
        UpdateRoutingRulesStatus();
        FragmentationLabel.Text = L("FragmentationTitle");
        FragmentationSettingsButton.Content = L("ConfigureFragmentation");
        UpdateFragmentationStatus();
        ToolsLabel.Text = L("Tools");
        CheckSshButton.Content = L("CheckSsh");
        InstallDependenciesButton.Content = L("InstallDependencies");
        RemoveDependenciesButton.Content = L("RemoveDependencies");
        RepairWintunButton.Content = L("RepairWintun");
        RestartAsAdminButton.Content = L("RestartAsAdmin");
        ElevationRestartButton.Content = L("RestartAsAdmin");
        ElevationNotice.Message = L("RunningWithoutElevation");

        AutomationProperties.SetName(ConnectionSwitch, L("Connection"));
    }

    private static string L(string key)
    {
        if (WindowsText.TryGetValue(key, out var text))
        {
            return UiText.Language == UiLanguage.Russian ? text.Russian : text.English;
        }

        return UiText.Get(key);
    }
}
