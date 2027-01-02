// AlicePC — Matter-устройство на ESP-IDF + esp-matter 1.5.1.
//
// Устройство объявляет себя как Casting Video Player (0x0023, rev 2), чтобы
// «Дом с Алисой» видел его как медиаустройство. Управление ПК — кластер On/Off;
// состояние ПК (STATE ON / STATE OFF по USB) пробрасывается в атрибут OnOff.
//
// Метаданные берутся из собственного DeviceInstanceInfoProvider (VendorName,
// ProductName, SerialNumber и т. д.). Номер и строка версии прошивки задаются
// в корневом CMakeLists.txt (PROJECT_VER_NUMBER / PROJECT_VER).

#include <cstdint>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <unistd.h>

#include <esp_attr.h>
#include <esp_err.h>
#include <esp_log.h>
#include <esp_mac.h>
#include <esp_system.h>
#include <esp_timer.h>
#include <freertos/FreeRTOS.h>
#include <freertos/queue.h>
#include <freertos/semphr.h>
#include <freertos/task.h>
#include <nvs_flash.h>
#include <nvs.h>
#include <errno.h>
#include <strings.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <esp_app_desc.h>
#include <esp_netif.h>
#include <driver/gpio.h>
#include "usb_link.h"
#include "led_status.h"
#include "ota_update.h"
#include "alice_net.h"

#include <esp_matter.h>
#include <esp_matter_providers.h>
#include <platform/PlatformManager.h>
#include <platform/DeviceInstanceInfoProvider.h>
#include <platform/CommissionableDataProvider.h>
#include <platform/DiagnosticDataProvider.h>
#include <platform/ESP32/DiagnosticDataProviderImpl.h>
#include <app/CommandHandler.h>
#include <app/CommandResponseHelper.h>
#include <app/ConcreteCommandPath.h>
#include <app/AttributeAccessInterface.h>
#include <app/AttributeAccessInterfaceRegistry.h>
#include <app/AttributeValueEncoder.h>
#include <app/server/Server.h>
#include <app/server/CommissioningWindowManager.h>
#include <app-common/zap-generated/cluster-objects.h>
#include <app/reporting/reporting.h>
#include <app/data-model/Decode.h>
#include <app/data-model/List.h>
#include <lib/support/CodeUtils.h>
#include <app/clusters/keypad-input-server/keypad-input-delegate.h>
#include <app/persistence/AttributePersistence.h>
#include <app/persistence/AttributePersistenceProviderInstance.h>
#include <app/persistence/DefaultAttributePersistenceProvider.h>
#include <platform/KeyValueStoreManager.h>
#include <platform/KvsPersistentStorageDelegate.h>

using namespace esp_matter;
using namespace chip::app::Clusters;
using namespace chip::DeviceLayer;

static const char *TAG = "alicepc";

// Matter-тип можно переопределить через USB (команда TYPE 0xXXX [rev]).
// Значение хранится в RTC-памяти (переживает программный сброс и factory
// reset), чтобы перебирать типы без перепрошивки. При полном снятии питания
// возвращается тип по умолчанию.
static constexpr uint32_t kDefaultDeviceTypeId = 0x0023;
static constexpr uint8_t kDefaultDeviceTypeVersion = 2;
static constexpr uint32_t kDeviceTypeTestMagic = 0x414C4943; // "ALIC"
RTC_NOINIT_ATTR static uint32_t gRtcDeviceTypeMagic;
RTC_NOINIT_ATTR static uint32_t gRtcDeviceTypeId;
RTC_NOINIT_ATTR static uint32_t gRtcDeviceTypeVersion;
static uint32_t gDeviceTypeId = kDefaultDeviceTypeId;
static uint8_t gDeviceTypeVersion = kDefaultDeviceTypeVersion;

static constexpr uint16_t kAliceVendorId = 0xFFF1;
static constexpr uint16_t kAliceProductId = 0x8001;
static constexpr const char *kVendorName = "Home Lab";
static constexpr const char *kProductName = "Smart PC On Dongle";
// Временное различающееся значение, чтобы выяснить, отображает ли его Яндекс
// (поле «Оригинальное название» / «Подпись продукта»).
static constexpr const char *kProductLabel = "Home Lab Smart PC On Dongle";
static constexpr const char *kHardwareVersionString = "1.0";
// Оставляем отличным от ProductName, чтобы понять, какое из полей Яндекс
// показывает как «Модель устройства» и «Имя устройства».
static constexpr const char *kNodeLabel = "Компьютер";

static uint8_t gDeviceMac[6] = {0};
static char gSerialNumber[24] = {0};
static uint16_t gTvEndpointId = 0;
// ep2 (Speaker 0x0022 / LevelControl / громкость) удалён из продукта (ADR-0004).
// Чтобы сохранить ID ep3=3 и ep4–6=4/5/6, id 2 резервируется пустым
// destroyable-эндпоинтом (gReservedEndpoint2) и освобождается после старта.
static endpoint_t *gReservedEndpoint2 = nullptr;
// Mode Select: endpoint 3 (device type 0x0027 rev1) — три именованных действия ПК.
// Label уходит в SupportedModes и (если Яндекс поддерживает Mode Select) становится
// подписью режима/кнопки; Mode (0/1/2) — значение для ChangeToMode/выбора лампы.
static uint16_t gModeSelectEndpointId = 0;

struct ModeSelectModeInfo {
    const char *label;   // SupportedModes[i].Label, UTF-8, <= 64 байт
    uint8_t mode;        // SupportedModes[i].Mode
    const char *action;  // hibernate|sleep|shutdown (для логов/действия агента)
};
static const ModeSelectModeInfo kModeSelectModes[] = {
    {"Гибернация", 0, "hibernate"},
    {"Сон",        1, "sleep"},
    {"Выключить",  2, "shutdown"},
};
static constexpr size_t kModeSelectModeCount = sizeof(kModeSelectModes) / sizeof(kModeSelectModes[0]);
static char kModeSelectDescription[] = "Действия ПК";
// ---- Action endpoints (ep4–ep6): взаимоисключающий выбор режима ------------
// Три On/Off-эндпоинта типа On/Off Light 0x0100 rev3 — «радиогруппа»:
// ровно один включён (gSelectedAction), и его действие выполняет основное
// устройство (endpoint 1) при выключении. Активный переключатель выключить
// нельзя: Off/Toggle-в-Off на нём возвращает ON через kActionSnapBackDelayUs.
// Тип — лампа (не розетка): Яндекс показывает состояние on/off иконкой;
// кластеры те же (Descriptor/Identify/Groups/OnOff), яркость не нужна.
static constexpr uint16_t kActionDeviceTypeId = 0x0100;
static constexpr uint8_t kActionDeviceTypeVersion = 3;
static constexpr uint64_t kActionSnapBackDelayUs = 70 * 1000; // 70 мс
// Задержка отложенного выбора после штатного Toggle неактивного эндпоинта
// (штатный Toggle сначала включает его false -> true, затем выбираем его).
static constexpr uint64_t kActionDeferredSelectDelayUs = 25 * 1000; // 25 мс

struct ActionEndpointInfo {
    const char *action;  // ACTION_SELECT/MAIN_OFF/PC_ACTION: hibernate|sleep|shutdown
};
static const ActionEndpointInfo kActionEndpoints[] = {
    {"hibernate"},
    {"sleep"},
    {"shutdown"},
};
static constexpr size_t kActionEndpointCount = sizeof(kActionEndpoints) / sizeof(kActionEndpoints[0]);
static_assert(kModeSelectModeCount == kActionEndpointCount,
              "ModeSelect modes and action endpoints must match");
static uint16_t gActionEndpointId[kActionEndpointCount] = {0};
static esp_timer_handle_t gActionSnapTimer[kActionEndpointCount] = {nullptr};
static esp_timer_handle_t gActionSelectTimer[kActionEndpointCount] = {nullptr};
// Выбранный режим: 0=hibernate (по умолчанию), 1=sleep, 2=shutdown.
// Синхронизируется с ModeSelect.CurrentMode (NONVOLATILE) и OnOff ep4–6.
static int gSelectedAction = 0;

static int actionIndexForEndpoint(uint16_t endpoint_id)
{
    for (size_t i = 0; i < kActionEndpointCount; ++i) {
        if (gActionEndpointId[i] != 0 && gActionEndpointId[i] == endpoint_id) {
            return static_cast<int>(i);
        }
    }
    return -1;
}
// Локальный отчёт ПК (STATE ON/OFF) тоже проходит через callback. Флаг не даёт
// принять его за команду из приложения.
static bool gReportingLocalState = false;

// ---- Агент: протокол @A| v2, состояние ПК, пробуждение WOL/HID ------------
// Транспорт этапа A — USB Serial/JTAG (COM15); на этапе B его заменит TinyUSB
// CDC, а вывод протокола останется в agentProtocolWriteLine().
static constexpr uint8_t kAgentProtoVersion = 2;
static constexpr uint32_t kAgentPendingTimeoutMs = 120 * 1000;  // 120 с — ожидание пробуждения
static constexpr uint32_t kAgentHeartbeatTimeoutMs = 20 * 1000; // 20 с — таймаут heartbeat (агент шлёт раз в 5 с)
static constexpr uint32_t kAgentTickMs = 1000;                  // проверка heartbeat раз в 1 с
// 0.7.7: в pending повторяем только WOL каждые ~10 с; HID и EV|WAKE — один раз.
static constexpr uint32_t kAgentWolRetryIntervalMs = 10 * 1000;
// Максимальная длина строки протокола (192 байта) enforced в usb_link
// (USB_LINK_MAX_LINE); длинные строки игнорируются до конца строки.
static constexpr char kAgentNvsNamespace[] = "alice_agent";

enum AgentHidKey : uint8_t {
    kAgentHidSpace = 0,
    kAgentHidEsc = 1,
    kAgentHidRClick = 2,
    kAgentHidNone = 3,
};

struct AgentConfig {
    bool hasMac;
    uint8_t wolMac[6];
    bool wolEnabled;
    uint8_t hidKey;
    bool hidEnabled;
};

struct WakeRequest {
    bool wol;
    bool hid;
    bool test;
    uint8_t wolAttempt;   // 0x7.7: 0 — первый WOL/HID/TEST; >0 — повтор WOL в pending
    uint32_t wakeGen;     // 0x7.7: поколение pending; старый queued-повтор отбрасывается
};

static AgentConfig gAgentCfg = {false, {0, 0, 0, 0, 0, 0}, true, kAgentHidSpace, true};
static bool gPcOn = false;          // pc: фактическое/оптимистичное состояние ПК (= OnOff ep1)
static bool gPcPending = false;     // pending: идёт ожидание подтверждения пробуждения
static int64_t gLastAgentOnMs = 0;  // lastOn: время STATE|ON агента или optimistic On
// M1: deadline текущего pending (lastOn + 120 с). Устаревший callback таймера
// (после нового On/pending) видит now < новый deadline и ничего не снимает.
static int64_t gWakeDeadlineMs = 0;
// 0.7.7: расписание повторов WOL в pending (под CHIP-стек-локом).
static int64_t gWakeNextRetryMs = 0;
static uint32_t gWakeAttempt = 0;
static uint32_t gWakeGeneration = 0;   // растёт на On и при снятии pending
static esp_timer_handle_t gWakeTimer = nullptr;
static esp_timer_handle_t gTickTimer = nullptr;
static QueueHandle_t gWakeQueue = nullptr;
static SemaphoreHandle_t gProtoMutex = nullptr;
// 0.7.3: OPEN/CLOSE окна сопряжения выполняются в CHIP-потоке
// (PlatformMgr().ScheduleWork + ожидание); gPairWorkMutex сериализует запросы,
// gPairWorkDone — сигнал завершения из CHIP-потока.
static SemaphoreHandle_t gPairWorkMutex = nullptr;
static SemaphoreHandle_t gPairWorkDone = nullptr;
// ---- 0.6.0: @A|PAIR / @A|RESET + окно сопряжения -------------------
// kPairWindowTimeoutSec = CONFIG_CHIP_DISCOVERY_TIMEOUT_SECS (900 с, 15 мин) —
// тот же таймаут, что у авто-окна после сброса/первого включения и у PAIR|OPEN.
static constexpr int64_t kPairWindowTimeoutSec = 900;
// 0.7.3: сколько ждать выполнения OPEN/CLOSE в CHIP-потоке (ответ агенту ≤~1–2 с).
static constexpr int kPairWorkTimeoutMs = 1500;
// Задержка ребута после @A|RESET|ok: обработчик USB/TCP-задачи должен успеть
// вернуться, а транспорт — дренировать очередь и отдать ok до ребута (ср. OTA_REBOOT_DELAY_MS=600).
static constexpr uint32_t kResetRebootDelayMs = 500;
static constexpr int kResetNvsAttempts = 3;
static volatile bool gMatterStarted = false;    // esp_matter::start() завершён
static bool gResetInProgress = false;  // RESET принят, ребут запланирован (0.7.0: атомарный claim, N4)
static esp_timer_handle_t gResetTimer = nullptr;
static volatile int64_t gPairWindowOpenedMs = 0;  // 0 = окно не открыто/не отслеживается
static int64_t gResetRequestedMs = 0;
static char gResetPendingKind[8] = {0};           // "pairing" | "full"
// Состояние, которое отдаёт MediaPlayback.CurrentState.
static uint8_t gPlaybackState =
    static_cast<uint8_t>(MediaPlayback::PlaybackStateEnum::kNotPlaying);
// Строки для необязательных атрибутов BasicInformation (значения читаются из
// провайдера; сами атрибуты должны существовать, чтобы попасть в AttributeList).
static char gManufacturingDate[] = "20261228";
static char gPartNumber[] = "1";
static char gProductLabelText[] = "Home Lab Smart PC On Dongle";
// Ранний провайдер персистентности нужен, чтобы записать NodeLabel до того,
// как BasicInformation (Matter 1.5.1) загрузит его из хранилища при старте.
static chip::KvsPersistentStorageDelegate gAttributeStorageDelegate;
static chip::app::DefaultAttributePersistenceProvider gAttributePersistenceProvider;

// Штатный ESP32-провайдер диагностики connectedhomeip не отдаёт часть
// счётчиков Wi-Fi для станции (BeaconLostCount, Packet*Count, CurrentMaxRate,
// OverrunCount) — его методы возвращают CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE.
// Наследуемся от него, чтобы логировать фактические чтения диагностики
// контроллером и при появлении источника данных подставить значения.
// Пока значения счётчиков остаются null (атрибуты nullable по спецификации).
class AliceDiagnosticProvider final : public DiagnosticDataProviderImpl
{
public:
    CHIP_ERROR GetTotalOperationalHours(uint32_t &hours) override
    {
        CHIP_ERROR err = DiagnosticDataProviderImpl::GetTotalOperationalHours(hours);
        ESP_LOGI(TAG, "DIAG_GD total_operational_hours=%u err=%s",
                 static_cast<unsigned>(hours), err.AsString());
        return err;
    }

    CHIP_ERROR GetBootReason(BootReasonType &reason) override
    {
        CHIP_ERROR err = DiagnosticDataProviderImpl::GetBootReason(reason);
        ESP_LOGI(TAG, "DIAG_GD boot_reason=%u err=%s",
                 static_cast<unsigned>(reason), err.AsString());
        return err;
    }

    CHIP_ERROR GetWiFiRssi(int8_t &rssi) override
    {
        CHIP_ERROR err = DiagnosticDataProviderImpl::GetWiFiRssi(rssi);
        ESP_LOGI(TAG, "DIAG_WIFI rssi=%d err=%s", static_cast<int>(rssi), err.AsString());
        return err;
    }

    CHIP_ERROR GetWiFiChannelNumber(uint16_t &channel) override
    {
        CHIP_ERROR err = DiagnosticDataProviderImpl::GetWiFiChannelNumber(channel);
        ESP_LOGI(TAG, "DIAG_WIFI channel=%u err=%s",
                 static_cast<unsigned>(channel), err.AsString());
        return err;
    }

    CHIP_ERROR GetWiFiSecurityType(WiFiNetworkDiagnostics::SecurityTypeEnum &type) override
    {
        CHIP_ERROR err = DiagnosticDataProviderImpl::GetWiFiSecurityType(type);
        ESP_LOGI(TAG, "DIAG_WIFI security_type=%u err=%s",
                 static_cast<unsigned>(type), err.AsString());
        return err;
    }

    CHIP_ERROR GetWiFiVersion(WiFiNetworkDiagnostics::WiFiVersionEnum &version) override
    {
        CHIP_ERROR err = DiagnosticDataProviderImpl::GetWiFiVersion(version);
        ESP_LOGI(TAG, "DIAG_WIFI version=%u err=%s",
                 static_cast<unsigned>(version), err.AsString());
        return err;
    }

    // Счётчики 802.11-кадров недоступны через публичный API ESP-IDF Wi-Fi STA.
    // Возвращаем UNSUPPORTED: кластер отдаст null (значение "недоступно"),
    // а не ошибку чтения атрибута.
    CHIP_ERROR GetWiFiBeaconLostCount(uint32_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI beacon_lost=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR GetWiFiBeaconRxCount(uint32_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI beacon_rx=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR GetWiFiPacketMulticastRxCount(uint32_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI multicast_rx=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR GetWiFiPacketMulticastTxCount(uint32_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI multicast_tx=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR GetWiFiPacketUnicastRxCount(uint32_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI unicast_rx=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR GetWiFiPacketUnicastTxCount(uint32_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI unicast_tx=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR GetWiFiCurrentMaxRate(uint64_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI current_max_rate=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR GetWiFiOverrunCount(uint64_t &) override
    {
        ESP_LOGI(TAG, "DIAG_WIFI overrun=unavailable");
        return CHIP_ERROR_UNSUPPORTED_CHIP_FEATURE;
    }

    CHIP_ERROR ResetWiFiNetworkDiagnosticsCounts() override
    {
        ESP_LOGI(TAG, "DIAG_WIFI reset_counts");
        return DiagnosticDataProviderImpl::ResetWiFiNetworkDiagnosticsCounts();
    }

    // Active*Faults: у always-on донгла с Wi-Fi нет аппаратных/радио/сетевых
    // неисправностей, поэтому отдаём пустые списки (атрибуты существуют и
    // читаются, подписка Яндекса на 0x33/0x05..0x07 принимается).
    CHIP_ERROR GetActiveHardwareFaults(GeneralFaults<kMaxHardwareFaults> &) override
    {
        ESP_LOGI(TAG, "DIAG_GD active_hardware_faults=0");
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetActiveRadioFaults(GeneralFaults<kMaxRadioFaults> &) override
    {
        ESP_LOGI(TAG, "DIAG_GD active_radio_faults=0");
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetActiveNetworkFaults(GeneralFaults<kMaxNetworkFaults> &) override
    {
        ESP_LOGI(TAG, "DIAG_GD active_network_faults=0");
        return CHIP_NO_ERROR;
    }
};

static AliceDiagnosticProvider gAliceDiagnosticProvider;

namespace {

CHIP_ERROR CopyString(const char *src, char *buf, size_t bufSize)
{
    const size_t len = strlen(src);
    if (bufSize < len + 1) {
        return CHIP_ERROR_BUFFER_TOO_SMALL;
    }
    memcpy(buf, src, len + 1);
    return CHIP_NO_ERROR;
}

} // namespace

// Данные устройства для BasicInformation. Провайдер ставится до
// esp_matter::start() через set_custom_device_instance_info_provider().
class AliceDeviceInfoProvider final : public DeviceInstanceInfoProvider
{
public:
    CHIP_ERROR GetVendorName(char *buf, size_t bufSize) override
    {
        return CopyString(kVendorName, buf, bufSize);
    }

    CHIP_ERROR GetVendorId(uint16_t &vendorId) override
    {
        vendorId = kAliceVendorId;
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetProductName(char *buf, size_t bufSize) override
    {
        return CopyString(kProductName, buf, bufSize);
    }

    CHIP_ERROR GetProductId(uint16_t &productId) override
    {
        productId = kAliceProductId;
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetPartNumber(char *buf, size_t bufSize) override
    {
        return CopyString("1", buf, bufSize);
    }

    CHIP_ERROR GetProductURL(char *buf, size_t bufSize) override
    {
        return CHIP_ERROR_NOT_IMPLEMENTED;
    }

    CHIP_ERROR GetProductLabel(char *buf, size_t bufSize) override
    {
        return CopyString(kProductLabel, buf, bufSize);
    }

    CHIP_ERROR GetSerialNumber(char *buf, size_t bufSize) override
    {
        return CopyString(gSerialNumber, buf, bufSize);
    }

    CHIP_ERROR GetManufacturingDate(uint16_t &year, uint8_t &month, uint8_t &day) override
    {
        year = 2026;
        month = 12;
        day = 28;
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetHardwareVersion(uint16_t &hardwareVersion) override
    {
        hardwareVersion = 1;
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetHardwareVersionString(char *buf, size_t bufSize) override
    {
        return CopyString(kHardwareVersionString, buf, bufSize);
    }

    CHIP_ERROR GetRotatingDeviceIdUniqueId(chip::MutableByteSpan &uniqueIdSpan) override
    {
        constexpr size_t kUniqueIdSize = 16;
        if (uniqueIdSpan.size() < kUniqueIdSize) {
            return CHIP_ERROR_BUFFER_TOO_SMALL;
        }
        // 10 байт префикса + 6 байт MAC. Не публиковать в открытых логах.
        uint8_t uniqueId[kUniqueIdSize] = {
            'A', 'l', 'i', 'c', 'e', 'P', 'C', 0x01, 0x00, 0x00,
        };
        memcpy(uniqueId + 10, gDeviceMac, sizeof(gDeviceMac));
        memcpy(uniqueIdSpan.data(), uniqueId, sizeof(uniqueId));
        uniqueIdSpan.reduce_size(sizeof(uniqueId));
        return CHIP_NO_ERROR;
    }
};

static AliceDeviceInfoProvider gDeviceInfoProvider;

// 0.5.0: собственные setup-параметры сопряжения (вместо тестовых
// 0xF00/20202021). SPAKE2+ verifier посчитан по CHIP-алгоритму
// (Spake2pVerifier::Generate: PBKDF2-HMAC-SHA256(passcode LE32, salt, 1000, 80) →
// w0(32) || L(65)) и сверен со старым тестовым вектором.
// QR: MT:-24J0S0.038Y617P910; ручной код: 12863436235 (VID 0xFFF1, PID 0x8001).
static constexpr uint16_t kSetupDiscriminator = 1443;      // 0x5A3
static constexpr uint32_t kSetupPasscode = 59371482;       // 8 цифр, диапазон Matter
static constexpr uint32_t kSetupSpake2pIterations = 1000;
// salt = base64 "kf+u437qUwSGQ3IvTJ6eOw==" (16 Б)
static constexpr uint8_t kSetupSpake2pSalt[16] = {
    0x91, 0xff, 0xae, 0xe3, 0x7e, 0xea, 0x53, 0x04, 0x86, 0x43, 0x72, 0x2f, 0x4c, 0x9e, 0x9e, 0x3b,
};
static constexpr uint8_t kSetupSpake2pVerifier[97] = {
    0xa0, 0x91, 0x95, 0x14, 0x67, 0xe3, 0x15, 0xb5, 0x54, 0x27, 0xa9, 0x2e, 0xe9, 0xf6, 0x9f, 0xcb,
    0x7d, 0x32, 0xeb, 0xbc, 0x08, 0x57, 0x97, 0x8c, 0x4b, 0x5b, 0x55, 0x1f, 0xd8, 0xe8, 0xba, 0xf8,
    0x04, 0x58, 0x19, 0x65, 0x82, 0xb5, 0x84, 0xfc, 0x94, 0xb5, 0xd2, 0x63, 0x0b, 0x16, 0x7b, 0xcd,
    0x26, 0x55, 0x86, 0xf7, 0x1d, 0x7a, 0x63, 0xe4, 0x6b, 0x51, 0x44, 0x9a, 0xd3, 0x3c, 0xef, 0x2c,
    0xb8, 0xc4, 0x20, 0xd2, 0xd3, 0x73, 0x34, 0x06, 0xe5, 0xd3, 0xc3, 0x8d, 0xc9, 0xb4, 0xe7, 0x41,
    0x37, 0xff, 0xc3, 0xa4, 0x5d, 0xf2, 0x38, 0x97, 0x75, 0x61, 0x12, 0x00, 0x9c, 0xfb, 0x17, 0x40,
    0x0c,
};

// Провайдер setup-параметров для PASE/QR: passcode, discriminator (BLE adv),
// salt/iterations/verifier (SPAKE2+). Ставится до esp_matter::start() через
// set_custom_commissionable_data_provider() (CONFIG_CUSTOM_COMMISSIONABLE_DATA_PROVIDER=y).
class HomeLabCommissionableDataProvider final : public chip::DeviceLayer::CommissionableDataProvider
{
public:
    CHIP_ERROR GetSetupDiscriminator(uint16_t &setupDiscriminator) override
    {
        setupDiscriminator = kSetupDiscriminator;
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR SetSetupDiscriminator(uint16_t setupDiscriminator) override
    {
        (void)setupDiscriminator;
        return CHIP_ERROR_NOT_IMPLEMENTED;
    }

    CHIP_ERROR GetSpake2pIterationCount(uint32_t &iterationCount) override
    {
        iterationCount = kSetupSpake2pIterations;
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetSpake2pSalt(chip::MutableByteSpan &saltBuf) override
    {
        constexpr size_t kSaltLen = sizeof(kSetupSpake2pSalt);
        if (saltBuf.size() < kSaltLen) {
            return CHIP_ERROR_BUFFER_TOO_SMALL;
        }
        memcpy(saltBuf.data(), kSetupSpake2pSalt, kSaltLen);
        saltBuf.reduce_size(kSaltLen);
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetSpake2pVerifier(chip::MutableByteSpan &verifierBuf, size_t &outVerifierLen) override
    {
        constexpr size_t kVerifierLen = sizeof(kSetupSpake2pVerifier);
        outVerifierLen = kVerifierLen;
        if (verifierBuf.size() < kVerifierLen) {
            return CHIP_ERROR_BUFFER_TOO_SMALL;
        }
        memcpy(verifierBuf.data(), kSetupSpake2pVerifier, kVerifierLen);
        verifierBuf.reduce_size(kVerifierLen);
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR GetSetupPasscode(uint32_t &setupPasscode) override
    {
        setupPasscode = kSetupPasscode;
        return CHIP_NO_ERROR;
    }

    CHIP_ERROR SetSetupPasscode(uint32_t setupPasscode) override
    {
        (void)setupPasscode;
        return CHIP_ERROR_NOT_IMPLEMENTED;
    }
};

static HomeLabCommissionableDataProvider gCommissionableDataProvider;

static void buildSerialNumber()
{
    snprintf(gSerialNumber, sizeof(gSerialNumber), "SMARTPCON-%02X%02X%02X%02X%02X%02X",
             gDeviceMac[0], gDeviceMac[1], gDeviceMac[2], gDeviceMac[3], gDeviceMac[4], gDeviceMac[5]);
}

// ---- Агент ПК: протокол @A| v2, состояние ПК, пробуждение WOL/HID ----------
// Транспорт этапа A — USB Serial/JTAG (CDC-консоль): приём строк в
// serialCommandTask(), вывод — только через agentProtocolWriteLine().
// На этапе B (TinyUSB CDC) заменяются только эти две точки, логика состояния
// и пробуждения остаётся прежней. Формат протокола — docs/protocol.md.

static bool readOnOffState(uint16_t endpoint_id, bool &on)
{
    esp_matter_attr_val_t val = esp_matter_invalid(nullptr);
    if (attribute::get_val(endpoint_id, OnOff::Id, OnOff::Attributes::OnOff::Id, &val) != ESP_OK) {
        return false;
    }
    if (val.type != ESP_MATTER_VAL_TYPE_BOOLEAN) {
        return false;
    }
    on = val.val.b;
    return true;
}

static int64_t agentNowMs()
{
    return esp_timer_get_time() / 1000;
}

static uint16_t agentSelectedLampEndpoint()
{
    if (gSelectedAction < 0 || static_cast<size_t>(gSelectedAction) >= kActionEndpointCount) {
        return gActionEndpointId[0];
    }
    return gActionEndpointId[gSelectedAction];
}

static const char *agentHidKeyName(uint8_t key)
{
    switch (key) {
    case kAgentHidSpace:
        return "SPACE";
    case kAgentHidEsc:
        return "ESC";
    case kAgentHidRClick:
        return "RCLICK";
    case kAgentHidNone:
        return "NONE";
    default:
        return "SPACE";
    }
}

static void agentFormatMac(const AgentConfig &cfg, char *buf, size_t bufSize)
{
    if (!cfg.hasMac) {
        snprintf(buf, bufSize, "-");
        return;
    }
    snprintf(buf, bufSize, "%02X%02X%02X%02X%02X%02X", cfg.wolMac[0], cfg.wolMac[1], cfg.wolMac[2],
             cfg.wolMac[3], cfg.wolMac[4], cfg.wolMac[5]);
}

static int agentHexNibble(char c)
{
    if (c >= '0' && c <= '9') {
        return c - '0';
    }
    if (c >= 'a' && c <= 'f') {
        return c - 'a' + 10;
    }
    if (c >= 'A' && c <= 'F') {
        return c - 'A' + 10;
    }
    return -1;
}

// MAC (M3, исправлено): 12 hex-цифр без разделителей (AABBCCDDEEFF — канонический
// формат агента/док) ИЛИ 6 байт через ':' или '-' (AA:BB:CC:DD:EE:FF /
// AA-BB-CC-DD-EE-FF). Ведущий, двойной, хвостовой разделитель и смешение типов —
// ошибка; разделитель только между байтами и только одного типа.
static bool agentParseMac(const char *text, uint8_t out[6])
{
    if (text == nullptr) {
        return false;
    }
    const size_t len = strlen(text);
    if (len == 12) {
        for (size_t i = 0; i < 6; ++i) {
            const int hi = agentHexNibble(text[2 * i]);
            const int lo = agentHexNibble(text[2 * i + 1]);
            if (hi < 0 || lo < 0) {
                return false;
            }
            out[i] = static_cast<uint8_t>((hi << 4) | lo);
        }
        return true;
    }
    if (len != 17) {
        return false;
    }
    char sep = 0;
    for (size_t i = 0; i < 6; ++i) {
        const size_t pos = i * 3;
        const int hi = agentHexNibble(text[pos]);
        const int lo = agentHexNibble(text[pos + 1]);
        if (hi < 0 || lo < 0) {
            return false;
        }
        out[i] = static_cast<uint8_t>((hi << 4) | lo);
        if (i < 5) {
            const char c = text[pos + 2];
            if (c != ':' && c != '-') {
                return false;
            }
            if (sep == 0) {
                sep = c;
            } else if (c != sep) {
                return false;
            }
        }
    }
    return true;
}

static bool agentParseHidKey(const char *text, uint8_t &out)
{
    if (text == nullptr) {
        return false;
    }
    if (strcasecmp(text, "SPACE") == 0) {
        out = kAgentHidSpace;
        return true;
    }
    if (strcasecmp(text, "ESC") == 0) {
        out = kAgentHidEsc;
        return true;
    }
    if (strcasecmp(text, "RCLICK") == 0) {
        out = kAgentHidRClick;
        return true;
    }
    if (strcasecmp(text, "NONE") == 0) {
        out = kAgentHidNone;
        return true;
    }
    return false;
}

// Единственная точка вывода протокольных строк. Мультиплексор (0.4.0):
//  - USB приоритетен по факту перечисления: alice_net_active() == false, пока
//    usb_link_mounted() → кадры идут только в USB-очередь (TinyUSB CDC);
//  - USB не смонтирован и TCP-клиент аутентифицирован → alice_net_active() ==
//    true → кадры идут в TCP TX-очередь (задача alice_net);
//  - ничего нет → USB-очередь (при !tud_mounted() дропает; агент пришлёт HELLO/GET).
// Логи в TCP НЕ идут: в эту функцию попадают только @A|-кадры протокола.
// gProtoMutex остаётся для проверок готовности в agentSendState/agentTickTimerCallback.
static bool agentProtocolWriteLineOk(const char *line)
{
    // После @A|OTA|OK и до перезагрузки прочие @A|-строки не отправляем:
    // агент уже ждёт переподключения донгла (см. the agent).
    if (ota_update_rebooting()) {
        return false;
    }
    if (alice_net_active()) {
        return alice_net_send_line(line);
    }
    return usb_link_queue_line(line);
}

static void agentProtocolWriteLine(const char *line)
{
    (void)agentProtocolWriteLineOk(line);
}

// ---- 0.7.7: кольцевой журнал событий донгла -----------------------
// Последние kJournalCapacity событий в статическом RAM-кольце (без heap и без
// стенных часов: t — uptime в мс). Формат строки (агент 0.7.14):
//   @A|JOURNAL|seq=<n>|t=<uptime_ms>|ev=<TYPE>|<k>=<v>|...
// Конец батча: @A|JOURNAL|end=1|last_seq=<n>; агент отвечает
// @A|JOURNAL|ACK|last_seq=<n> — записи с seq <= last_seq удаляются из кольца.
// Журнал отдаётся только агенту, приславшему в HELLO journal=1 (эта же сессия
// USB/TCP: capability привязана к эпохе монтирования USB / эпохе TCP-клиента);
// старый агент 0.7.13 журнал не получает. События пишутся всегда, в т.ч. когда
// агент спит; после выдачи и ACK кольцо освобождается, новые события не теряются.
static constexpr uint32_t kJournalCapacity = 64;
// 65 Б текста: худший случай (IPv4 255.255.255.255 + err=send_failed + test=1)
// ровно 65; структура JournalEntry при этом всё равно 80 Б (выравнивание 8).
static constexpr uint32_t kJournalTextMax = 65;
static constexpr uint32_t kJournalAckTimeoutMs = 10 * 1000;
static constexpr uint32_t kJournalLinePaceMs = 20;

enum JournalEvent : uint8_t {
    kJEvAliceCmd = 0,
    kJEvWakeStart,
    kJEvWol,
    kJEvHid,
    kJEvWake,
    kJEvWakeTimeout,
    kJEvAgentState,
    kJEvMainOff,
    kJEvMainOffCancelled,
    kJEvWifiUp,
    kJEvWifiDown,
    kJEvUsbMounted,
    kJEvUsbUnmounted,
    kJEvHeartbeatTimeout,
    kJEvCount
};

static const char *const kJournalEventNames[kJEvCount] = {
    "ALICE_CMD",   "WAKE_START",   "WOL",          "HID",          "WAKE",
    "WAKE_TIMEOUT", "AGENT_STATE", "MAIN_OFF",     "MAIN_OFF_CANCELLED",
    "WIFI_UP",     "WIFI_DOWN",    "USB_MOUNTED",  "USB_UNMOUNTED", "HEARTBEAT_TIMEOUT",
};

struct JournalEntry {
    uint64_t t_ms;
    uint32_t seq;
    uint8_t ev;
    uint8_t len;
    char text[kJournalTextMax];
};

enum JournalTxState : uint8_t { kJournalIdle = 0, kJournalSending = 1, kJournalWaitAck = 2 };

static JournalEntry gJournalRing[kJournalCapacity];
static portMUX_TYPE gJournalMux = portMUX_INITIALIZER_UNLOCKED;
static uint32_t gJournalStart = 0;        // индекс самой старой записи
static uint32_t gJournalCount = 0;        // сколько записей в кольце (0..capacity)
static uint32_t gJournalNextSeq = 1;      // seq следующей записи
static uint32_t gJournalDropped = 0;      // сколько вытеснено переполнением (диагностика)
static uint8_t gJournalState = kJournalIdle;
static uint32_t gJournalBatchLastSeq = 0; // last_seq отправленного батча (ждём ACK)
static uint64_t gJournalBatchSentMs = 0;  // uptime_ms постановки end в очередь (таймаут ACK)
static bool gJournalBatchTcp = false;     // транспорт батча (для обнаружения реконнекта)
static uint32_t gJournalBatchConn = 0;    // эпоха TCP-клиента / USB-монтирования батча
static TaskHandle_t gJournalTask = nullptr;
static bool gJournalCapUsb = false;       // агент этого USB-подключения прислал journal=1
static uint32_t gJournalCapUsbEpoch = 0;
static bool gJournalCapTcp = false;       // агент этой TCP-сессии прислал journal=1
static uint32_t gJournalCapTcpEpoch = 0;
static bool gJournalUsbMounted = false;   // для событий USB_MOUNTED/UNMOUNTED (поллинг)
static bool gJournalWifiUp = false;       // для событий WIFI_UP/DOWN (поллинг IP)
static uint32_t gJournalWifiIp = 0;

static bool journalNowMs(uint64_t *out)
{
    if (out == nullptr) {
        return false;
    }
    *out = static_cast<uint64_t>(esp_timer_get_time() / 1000);
    return true;
}

// Добавить событие в кольцо. Текст (k=v|...) форматируется до критической секции;
// при переполнении затирается самая старая запись. Вызывается из любых задач,
// включая CHIP-задачу под стек-локом (порт-мьютекс — лист, CHIP-лок не берём).
static void journalAdd(JournalEvent ev, const char *fmt, ...)
{
    char text[kJournalTextMax + 1];
    va_list args;
    va_start(args, fmt);
    const int n = vsnprintf(text, sizeof(text), fmt, args);
    va_end(args);
    if (n < 0) {
        text[0] = '\0';
    }
    const uint64_t t = static_cast<uint64_t>(esp_timer_get_time() / 1000);
    portENTER_CRITICAL(&gJournalMux);
    if (gJournalCount >= kJournalCapacity) {
        gJournalStart = (gJournalStart + 1) % kJournalCapacity;
        gJournalCount = kJournalCapacity - 1;
        gJournalDropped++;
    }
    JournalEntry &e = gJournalRing[(gJournalStart + gJournalCount) % kJournalCapacity];
    e.t_ms = t;
    e.seq = gJournalNextSeq++;
    e.ev = static_cast<uint8_t>(ev);
    e.len = static_cast<uint8_t>(strnlen(text, kJournalTextMax));
    if (e.len > 0) {
        memcpy(e.text, text, e.len);
    }
    gJournalCount++;
    portEXIT_CRITICAL(&gJournalMux);
}

// Есть ли активный агент с journal=1 на текущем транспорте (USB приоритетен).
static bool journalCapActive()
{
    const bool usbMounted = usb_link_mounted();
    const bool netActive = alice_net_active();
    const uint32_t usbEpoch = usb_link_mount_epoch();
    const uint32_t tcpEpoch = alice_net_client_epoch();
    bool ok = false;
    portENTER_CRITICAL(&gJournalMux);
    if (netActive) {
        ok = gJournalCapTcp && gJournalCapTcpEpoch == tcpEpoch;
    } else if (usbMounted) {
        ok = gJournalCapUsb && gJournalCapUsbEpoch == usbEpoch;
    }
    portEXIT_CRITICAL(&gJournalMux);
    return ok;
}

// Текущее соединение (транспорт + эпоха) — для привязки батча и обнаружения
// реконнекта: новый HELLO на другом подключении не ждёт ACK-таймаут старого.
static bool journalActiveConn(bool *tcp, uint32_t *connId)
{
    if (alice_net_active()) {
        if (tcp != nullptr) {
            *tcp = true;
        }
        if (connId != nullptr) {
            *connId = alice_net_client_epoch();
        }
        return true;
    }
    if (usb_link_mounted()) {
        if (tcp != nullptr) {
            *tcp = false;
        }
        if (connId != nullptr) {
            *connId = usb_link_mount_epoch();
        }
        return true;
    }
    return false;
}

// 0.7.7 fix m1: выдача привязана к соединению батча на всё время SENDING/end.
// true только если capability активна на ТЕКУЩЕМ соединении и оно совпадает с
// соединением батча (tcp + epoch/connId); reason — причина отказа для лога.
static bool journalBatchAllowed(bool batchTcp, uint32_t batchConn, const char **reason)
{
    if (!journalCapActive()) {
        if (reason != nullptr) {
            *reason = "capability_lost";
        }
        return false;
    }
    bool curTcp = false;
    uint32_t curId = 0;
    if (!journalActiveConn(&curTcp, &curId)) {
        if (reason != nullptr) {
            *reason = "no_transport";
        }
        return false;
    }
    if (curTcp != batchTcp || curId != batchConn) {
        if (reason != nullptr) {
            *reason = "conn_changed";
        }
        return false;
    }
    return true;
}

static void journalSetCapability(bool usb, bool hasJournal)
{
    const uint32_t usbEpoch = usb_link_mount_epoch();
    const uint32_t tcpEpoch = alice_net_client_epoch();
    portENTER_CRITICAL(&gJournalMux);
    if (usb) {
        gJournalCapUsb = hasJournal;
        gJournalCapUsbEpoch = usbEpoch;
    } else {
        gJournalCapTcp = hasJournal;
        gJournalCapTcpEpoch = tcpEpoch;
    }
    portEXIT_CRITICAL(&gJournalMux);
}

static void journalRequestDelivery()
{
    if (gJournalTask != nullptr) {
        (void)xTaskNotifyGive(gJournalTask);
    }
}

// HELLO от агента: capability журнала — только для этого подключения/сессии.
// HELLO без journal=1 (старый агент 0.7.13) снимает capability.
static void journalHandleHello(bool usb, bool hasJournal)
{
    journalSetCapability(usb, hasJournal);
    ESP_LOGI(TAG, "JOURNAL_CAP src=%s journal=%d", usb ? "usb" : "tcp", hasJournal ? 1 : 0);
    if (hasJournal) {
        journalRequestDelivery();
    }
}

// ACK|last_seq=<n>: очистить seq <= last_seq, но только пока ждём ACK батча.
// m1: ACK принимается только с того же соединения (tcp/epoch), что и батч, и
// только при last_seq <= batchLast; иначе — rejected без очистки (новые записи
// seq > batchLast и неподтверждённый батч не трогаются). Новые записи остаются;
// после полного ACK (last_seq == batchLast), если они есть, отдаём следующий батч.
static void journalHandleAck(uint32_t lastSeq)
{
    uint8_t state = 0;
    uint32_t batchLast = 0;
    uint32_t cleared = 0;
    uint32_t remaining = 0;
    bool done = false;
    bool rejected = false;
    const char *rejectReason = "";
    bool curTcp = false;
    uint32_t curId = 0;
    const bool connKnown = journalActiveConn(&curTcp, &curId);
    portENTER_CRITICAL(&gJournalMux);
    state = gJournalState;
    batchLast = gJournalBatchLastSeq;
    if (state == kJournalWaitAck) {
        if (!connKnown) {
            rejected = true;
            rejectReason = "no_transport";
        } else if (gJournalBatchTcp != curTcp || gJournalBatchConn != curId) {
            rejected = true;
            rejectReason = "conn_changed";
        } else if (lastSeq > batchLast) {
            // ACK не может снять больше, чем было в отправленном батче (m1):
            // иначе он очистил бы новые события, которых агент не получал.
            rejected = true;
            rejectReason = "bad_last_seq";
        } else {
            while (gJournalCount > 0 && gJournalRing[gJournalStart].seq <= lastSeq) {
                gJournalStart = (gJournalStart + 1) % kJournalCapacity;
                gJournalCount--;
                cleared++;
            }
            remaining = gJournalCount;
            if (lastSeq == batchLast) {
                gJournalState = kJournalIdle;
                gJournalBatchLastSeq = 0;
                done = true;
            }
        }
    }
    portEXIT_CRITICAL(&gJournalMux);
    if (rejected) {
        ESP_LOGW(TAG, "JOURNAL_ACK rejected reason=%s last_seq=%lu batch_last_seq=%lu", rejectReason,
                 static_cast<unsigned long>(lastSeq), static_cast<unsigned long>(batchLast));
        return;
    }
    if (state != kJournalWaitAck) {
        ESP_LOGI(TAG, "JOURNAL_ACK ignored last_seq=%lu state=%u",
                 static_cast<unsigned long>(lastSeq), static_cast<unsigned>(state));
        return;
    }
    if (!done) {
        // Частичный ACK (last_seq < batchLast): подтверждённое снимаем, батч ждём дальше.
        ESP_LOGI(TAG, "JOURNAL_ACK partial last_seq=%lu batch_last_seq=%lu cleared=%lu remaining=%lu",
                 static_cast<unsigned long>(lastSeq), static_cast<unsigned long>(batchLast),
                 static_cast<unsigned long>(cleared), static_cast<unsigned long>(remaining));
        return;
    }
    ESP_LOGI(TAG, "JOURNAL_ACK last_seq=%lu batch_last_seq=%lu cleared=%lu remaining=%lu",
             static_cast<unsigned long>(lastSeq), static_cast<unsigned long>(batchLast),
             static_cast<unsigned long>(cleared), static_cast<unsigned long>(remaining));
    if (remaining > 0) {
        journalRequestDelivery();
    }
}

// Выдать неподтверждённые записи: одна строка за ~20 мс (не блокируем Matter),
// затем end=1|last_seq. Во время выдачи state=SENDING (ACK игнорируется), после
// постановки end — WAIT_ACK; ACK снимает записи и state. Если ACK не пришёл за
// kJournalAckTimeoutMs, записи остаются, повтор — по следующему HELLO/GET.
static void journalDeliver()
{
    if (!journalCapActive()) {
        return;
    }
    uint32_t firstSeq = 0;
    uint32_t lastSeq = 0;
    uint32_t batchCount = 0;
    bool timedOut = false;
    bool timedOutReconnect = false;
    uint32_t timedOutSeq = 0;
    uint64_t now = 0;
    bool connTcp = false;
    uint32_t connId = 0;
    journalActiveConn(&connTcp, &connId);
    journalNowMs(&now);
    portENTER_CRITICAL(&gJournalMux);
    if (gJournalState == kJournalWaitAck) {
        const bool sameConn = (gJournalBatchTcp == connTcp && gJournalBatchConn == connId);
        if (sameConn && now - gJournalBatchSentMs < kJournalAckTimeoutMs) {
            portEXIT_CRITICAL(&gJournalMux);
            return;
        }
        timedOut = true;
        timedOutReconnect = !sameConn;
        timedOutSeq = gJournalBatchLastSeq;
        gJournalState = kJournalIdle;
        gJournalBatchLastSeq = 0;
    }
    if (gJournalState != kJournalIdle) {
        portEXIT_CRITICAL(&gJournalMux);
        return;
    }
    if (gJournalCount == 0) {
        portEXIT_CRITICAL(&gJournalMux);
        if (timedOut) {
            ESP_LOGW(TAG, "JOURNAL_ACK_TIMEOUT last_seq=%lu empty=1",
                     static_cast<unsigned long>(timedOutSeq));
        }
        return;
    }
    firstSeq = gJournalRing[gJournalStart].seq;
    lastSeq = gJournalRing[(gJournalStart + gJournalCount - 1) % kJournalCapacity].seq;
    batchCount = gJournalCount;
    gJournalState = kJournalSending;
    gJournalBatchLastSeq = lastSeq;
    gJournalBatchTcp = connTcp;
    gJournalBatchConn = connId;
    portEXIT_CRITICAL(&gJournalMux);
    if (timedOut) {
        ESP_LOGW(TAG, "JOURNAL_ACK_TIMEOUT last_seq=%lu retry=1 reconnect=%d",
                 static_cast<unsigned long>(timedOutSeq), timedOutReconnect ? 1 : 0);
    }
    ESP_LOGI(TAG, "JOURNAL_TX_START count=%lu first_seq=%lu last_seq=%lu",
             static_cast<unsigned long>(batchCount), static_cast<unsigned long>(firstSeq),
             static_cast<unsigned long>(lastSeq));
    uint32_t sent = 0;
    bool aborted = false;
    const char *abortReason = "send_failed";
    for (uint32_t s = firstSeq;; ++s) {
        JournalEntry entry;
        bool found = false;
        portENTER_CRITICAL(&gJournalMux);
        for (uint32_t i = 0; i < gJournalCount; ++i) {
            const JournalEntry &cand = gJournalRing[(gJournalStart + i) % kJournalCapacity];
            if (cand.seq == s) {
                entry = cand;
                found = true;
                break;
            }
            if (cand.seq > s) {
                break;
            }
        }
        portEXIT_CRITICAL(&gJournalMux);
        if (found) {
            char line[192];
            const char *evName = (entry.ev < static_cast<uint8_t>(kJEvCount))
                                     ? kJournalEventNames[entry.ev]
                                     : "UNKNOWN";
            if (entry.len > 0) {
                snprintf(line, sizeof(line), "@A|JOURNAL|seq=%lu|t=%llu|ev=%s|%.*s",
                         static_cast<unsigned long>(entry.seq),
                         static_cast<unsigned long long>(entry.t_ms), evName,
                         static_cast<int>(entry.len), entry.text);
            } else {
                snprintf(line, sizeof(line), "@A|JOURNAL|seq=%lu|t=%llu|ev=%s",
                         static_cast<unsigned long>(entry.seq),
                         static_cast<unsigned long long>(entry.t_ms), evName);
            }
            bool sentOk = false;
            abortReason = "send_failed";
            for (int attempt = 0; attempt < 10 && !sentOk; ++attempt) {
                // m1: перед КАЖДОЙ строкой — то же соединение (tcp+epoch) и capability;
                // смена транспорта/реконнект → abort, записи остаются, end не шлём.
                if (!journalBatchAllowed(connTcp, connId, &abortReason)) {
                    break;
                }
                sentOk = agentProtocolWriteLineOk(line);
                if (!sentOk) {
                    vTaskDelay(pdMS_TO_TICKS(20));
                }
            }
            if (!sentOk) {
                aborted = true;
                break;
            }
            sent++;
            vTaskDelay(pdMS_TO_TICKS(kJournalLinePaceMs));
        }
        if (s == lastSeq) {
            break;
        }
    }
    if (aborted) {
        portENTER_CRITICAL(&gJournalMux);
        if (gJournalState == kJournalSending) {
            gJournalState = kJournalIdle;
            gJournalBatchLastSeq = 0;
        }
        portEXIT_CRITICAL(&gJournalMux);
        ESP_LOGW(TAG, "JOURNAL_TX_ABORT sent=%lu last_seq=%lu reason=%s stage=line",
                 static_cast<unsigned long>(sent), static_cast<unsigned long>(lastSeq), abortReason);
        return;
    }
    // m1: перед end ещё раз проверяем привязку к соединению/батчу. Если оно
    // сменилось — end НЕ отправляем, state остаётся Idle, полный неподтверждённый
    // батч переотдастся по следующему HELLO/GET уже на новом соединении.
    if (!journalBatchAllowed(connTcp, connId, &abortReason)) {
        portENTER_CRITICAL(&gJournalMux);
        if (gJournalState == kJournalSending) {
            gJournalState = kJournalIdle;
            gJournalBatchLastSeq = 0;
        }
        portEXIT_CRITICAL(&gJournalMux);
        ESP_LOGW(TAG, "JOURNAL_TX_ABORT sent=%lu last_seq=%lu reason=%s stage=end",
                 static_cast<unsigned long>(sent), static_cast<unsigned long>(lastSeq), abortReason);
        return;
    }
    // WAIT_ACK ставим ДО постановки end в очередь: агент может ответить ACK
    // раньше, чем наша задача продолжит работу (USB-задача приоритетнее).
    journalNowMs(&now);
    portENTER_CRITICAL(&gJournalMux);
    gJournalState = kJournalWaitAck;
    gJournalBatchSentMs = now;
    portEXIT_CRITICAL(&gJournalMux);
    // 0.7.8: first_seq — seq первой записи батча (firstSeq). Агент 0.7.15
    // проверяет полноту/непрерывность seq first_seq..last_seq и при пропуске не ACK-ит
    // (старый агент 0.7.14 лишнее поле игнорирует; last_seq — как раньше).
    char endLine[96];
    snprintf(endLine, sizeof(endLine), "@A|JOURNAL|end=1|first_seq=%lu|last_seq=%lu",
             static_cast<unsigned long>(firstSeq), static_cast<unsigned long>(lastSeq));
    bool endOk = false;
    abortReason = "send_failed";
    for (int attempt = 0; attempt < 10 && !endOk; ++attempt) {
        if (!journalBatchAllowed(connTcp, connId, &abortReason)) {
            break;
        }
        endOk = agentProtocolWriteLineOk(endLine);
        if (!endOk) {
            vTaskDelay(pdMS_TO_TICKS(20));
        }
    }
    if (!endOk) {
        portENTER_CRITICAL(&gJournalMux);
        if (gJournalState == kJournalWaitAck) {
            gJournalState = kJournalIdle;
            gJournalBatchLastSeq = 0;
        }
        portEXIT_CRITICAL(&gJournalMux);
        ESP_LOGW(TAG, "JOURNAL_TX_ABORT sent=%lu last_seq=%lu reason=%s stage=end",
                 static_cast<unsigned long>(sent), static_cast<unsigned long>(lastSeq), abortReason);
        return;
    }
    ESP_LOGI(TAG, "JOURNAL_TX_END sent=%lu last_seq=%lu", static_cast<unsigned long>(sent),
             static_cast<unsigned long>(lastSeq));
}

// Задача журнала: спит на уведомлении, выдача — с темпом; WOL/HID её не ждут.
static void agentJournalTask(void *arg)
{
    (void)arg;
    while (true) {
        (void)ulTaskNotifyTake(pdTRUE, portMAX_DELAY);
        journalDeliver();
    }
}

// Wi-Fi: поллинг IP в тике; WIFI_UP при появлении/смене адреса, WIFI_DOWN при
// пропадании (виден в журнале и в dongle.log агента после сна/переподключения).
static void journalPollWifi()
{
    esp_netif_t *netif = esp_netif_get_handle_from_ifkey("WIFI_STA_DEF");
    esp_netif_ip_info_t ipInfo;
    memset(&ipInfo, 0, sizeof(ipInfo));
    const bool up = netif != nullptr && esp_netif_get_ip_info(netif, &ipInfo) == ESP_OK &&
                    ipInfo.ip.addr != 0;
    const uint32_t ip = up ? ipInfo.ip.addr : 0;
    bool wasUp = false;
    uint32_t prevIp = 0;
    portENTER_CRITICAL(&gJournalMux);
    wasUp = gJournalWifiUp;
    prevIp = gJournalWifiIp;
    gJournalWifiUp = up;
    gJournalWifiIp = ip;
    portEXIT_CRITICAL(&gJournalMux);
    if (up) {
        char ipstr[16];
        snprintf(ipstr, sizeof(ipstr), "%u.%u.%u.%u", static_cast<unsigned>(ip & 0xFF),
                 static_cast<unsigned>((ip >> 8) & 0xFF), static_cast<unsigned>((ip >> 16) & 0xFF),
                 static_cast<unsigned>((ip >> 24) & 0xFF));
        if (!wasUp) {
            journalAdd(kJEvWifiUp, "ip=%s", ipstr);
        } else if (prevIp != ip) {
            journalAdd(kJEvWifiUp, "ip=%s|changed=1", ipstr);
        }
    } else if (wasUp) {
        if (prevIp != 0) {
            char ipstr[16];
            snprintf(ipstr, sizeof(ipstr), "%u.%u.%u.%u", static_cast<unsigned>(prevIp & 0xFF),
                     static_cast<unsigned>((prevIp >> 8) & 0xFF),
                     static_cast<unsigned>((prevIp >> 16) & 0xFF),
                     static_cast<unsigned>((prevIp >> 24) & 0xFF));
            journalAdd(kJEvWifiDown, "ip=%s", ipstr);
        } else {
            journalAdd(kJEvWifiDown, "");
        }
    }
}

// USB: события монтирования/размонтирования (поллинг в тике, 1 с). Снятие
// монтирования сразу снимает capability журнала этого USB-подключения.
static void journalPollUsb()
{
    const bool mounted = usb_link_mounted();
    bool was = false;
    portENTER_CRITICAL(&gJournalMux);
    was = gJournalUsbMounted;
    gJournalUsbMounted = mounted;
    if (!mounted) {
        gJournalCapUsb = false;
    }
    portEXIT_CRITICAL(&gJournalMux);
    if (mounted && !was) {
        journalAdd(kJEvUsbMounted, "");
    } else if (!mounted && was) {
        journalAdd(kJEvUsbUnmounted, "");
    }
}

static void agentSendErr(const char *cmd, const char *reason)
{
    char buf[128];
    snprintf(buf, sizeof(buf), "@A|ERR|cmd=%s|reason=%s", cmd, reason);
    agentProtocolWriteLine(buf);
}

// 0.4.1 (N3): net=1|net_ver=1 в HELLO — только если alice_net_start() вернул OK;
// иначе net=0|net_ver=0 (не обещаем агенту Wi‑Fi-транспорт, которого нет).
static volatile bool gNetReady = false;

static void agentSendHello()
{
    AgentConfig cfg;
    uint16_t lamps[kActionEndpointCount];
    {
        esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
        cfg = gAgentCfg;
        for (size_t i = 0; i < kActionEndpointCount; ++i) {
            lamps[i] = gActionEndpointId[i];
        }
    }
    char mac[16];
    agentFormatMac(cfg, mac, sizeof(mac));
    char lampsBuf[32] = {0};
    size_t lampsLen = 0;
    for (size_t i = 0; i < kActionEndpointCount; ++i) {
        const int n = snprintf(lampsBuf + lampsLen, sizeof(lampsBuf) - lampsLen, "%s%u",
                               i == 0 ? "" : ",", static_cast<unsigned>(lamps[i]));
        if (n < 0 || static_cast<size_t>(n) >= sizeof(lampsBuf) - lampsLen) {
            break;
        }
        lampsLen += static_cast<size_t>(n);
    }
    char buf[192];
    // 0.4.2 (N11): net=1|net_ver=1 — только если alice_net_start() OK И сокеты
    // TCP/UDP реально созданы/привязаны (alice_net_ready()); иначе net=0|net_ver=0.
    const bool net_ok = gNetReady && alice_net_ready();
    snprintf(buf, sizeof(buf),
             "@A|HELLO|fw=%s|proto=%u|lamps=%s|wol=1|mac=%s|hid=%s|wol_enabled=%d|hid_enabled=%d|ota=%d|net=%d|net_ver=%u|journal=1",
             esp_app_get_description()->version, static_cast<unsigned>(kAgentProtoVersion), lampsBuf, mac,
             agentHidKeyName(cfg.hidKey), cfg.wolEnabled ? 1 : 0, cfg.hidEnabled ? 1 : 0,
             ota_update_available() ? 1 : 0, net_ok ? 1 : 0, net_ok ? 1u : 0u);
    agentProtocolWriteLine(buf);
}

// Снимок: pc/pending/sel + состояния трёх лампочек. Строка собирается под
// стек-локом, пишется после его снятия.
static void agentSendState()
{
    if (gProtoMutex == nullptr) {
        return;
    }
    char buf[192];
    size_t len = 0;
    {
        esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
        led_status_set_pc(gPcOn, gPcPending);
        len = static_cast<size_t>(snprintf(buf, sizeof(buf), "@A|STATE|pc=%d|pending=%d|sel=%u|lamps=",
                                           gPcOn ? 1 : 0, gPcPending ? 1 : 0,
                                           static_cast<unsigned>(agentSelectedLampEndpoint())));
        for (size_t i = 0; i < kActionEndpointCount; ++i) {
            bool on = false;
            const bool ok = readOnOffState(gActionEndpointId[i], on);
            const int n = snprintf(buf + len, sizeof(buf) - len, "%s%u:%d", i == 0 ? "" : ",",
                                   static_cast<unsigned>(gActionEndpointId[i]), (ok && on) ? 1 : 0);
            if (n < 0 || static_cast<size_t>(n) >= sizeof(buf) - len) {
                break;
            }
            len += static_cast<size_t>(n);
        }
    }
    agentProtocolWriteLine(buf);
}

static void agentSendMainOff(uint16_t sel)
{
    char buf[96];
    snprintf(buf, sizeof(buf), "@A|EV|MAIN_OFF|sel=%u", static_cast<unsigned>(sel));
    agentProtocolWriteLine(buf);
}

static void agentSendConfigOk()
{
    AgentConfig cfg;
    {
        esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
        cfg = gAgentCfg;
    }
    char mac[16];
    agentFormatMac(cfg, mac, sizeof(mac));
    char buf[160];
    snprintf(buf, sizeof(buf), "@A|CONFIG|ok|wol=1|mac=%s|hid=%s|wol_enabled=%d|hid_enabled=%d", mac,
             agentHidKeyName(cfg.hidKey), cfg.wolEnabled ? 1 : 0, cfg.hidEnabled ? 1 : 0);
    agentProtocolWriteLine(buf);
}

static void agentSendEvWake(bool wol, bool hid, bool hidMounted, bool test)
{
    char buf[128];
    snprintf(buf, sizeof(buf), "@A|EV|WAKE|wol=%d|hid=%d|hid_mounted=%d|reason=%s", wol ? 1 : 0,
             hid ? 1 : 0, hidMounted ? 1 : 0, test ? "test" : "cmd");
    agentProtocolWriteLine(buf);
}

// NVS: namespace alice_agent, ключи wol_mac blob[6], wol_enabled u8,
// hid_key u8 (0 SPACE/1 ESC/2 RCLICK/3 NONE), hid_enabled u8.
// hasMac = MAC ненулевой (все нули = MAC не задан).
static void agentLoadConfig()
{
    gAgentCfg = AgentConfig{false, {0, 0, 0, 0, 0, 0}, true, static_cast<uint8_t>(kAgentHidSpace), true};
    nvs_handle_t handle;
    const esp_err_t openErr = nvs_open(kAgentNvsNamespace, NVS_READONLY, &handle);
    if (openErr != ESP_OK) {
        ESP_LOGI(TAG, "AGENT_CONFIG defaults reason=no_namespace err=%d", static_cast<int>(openErr));
        return;
    }
    size_t macLen = sizeof(gAgentCfg.wolMac);
    if (nvs_get_blob(handle, "wol_mac", gAgentCfg.wolMac, &macLen) == ESP_OK && macLen == 6) {
        for (size_t i = 0; i < sizeof(gAgentCfg.wolMac); ++i) {
            if (gAgentCfg.wolMac[i] != 0) {
                gAgentCfg.hasMac = true;
                break;
            }
        }
    }
    if (!gAgentCfg.hasMac) {
        memset(gAgentCfg.wolMac, 0, sizeof(gAgentCfg.wolMac));
    }
    uint8_t u8 = 0;
    if (nvs_get_u8(handle, "wol_enabled", &u8) == ESP_OK) {
        gAgentCfg.wolEnabled = (u8 != 0);
    }
    if (nvs_get_u8(handle, "hid_key", &u8) == ESP_OK && u8 <= kAgentHidNone) {
        gAgentCfg.hidKey = u8;
    }
    if (nvs_get_u8(handle, "hid_enabled", &u8) == ESP_OK) {
        gAgentCfg.hidEnabled = (u8 != 0);
    }
    nvs_close(handle);
    char mac[16];
    agentFormatMac(gAgentCfg, mac, sizeof(mac));
    ESP_LOGI(TAG, "AGENT_CONFIG loaded mac=%s hid=%s wol_enabled=%d hid_enabled=%d", mac,
             agentHidKeyName(gAgentCfg.hidKey), gAgentCfg.wolEnabled ? 1 : 0,
             gAgentCfg.hidEnabled ? 1 : 0);
}

static esp_err_t agentSaveConfig(const AgentConfig &cfg)
{
    nvs_handle_t handle;
    esp_err_t err = nvs_open(kAgentNvsNamespace, NVS_READWRITE, &handle);
    if (err != ESP_OK) {
        return err;
    }
    err = nvs_set_blob(handle, "wol_mac", cfg.wolMac, sizeof(cfg.wolMac));
    if (err == ESP_OK) {
        err = nvs_set_u8(handle, "wol_enabled", cfg.wolEnabled ? 1 : 0);
    }
    if (err == ESP_OK) {
        err = nvs_set_u8(handle, "hid_key", cfg.hidKey);
    }
    if (err == ESP_OK) {
        err = nvs_set_u8(handle, "hid_enabled", cfg.hidEnabled ? 1 : 0);
    }
    if (err == ESP_OK) {
        err = nvs_commit(handle);
    }
    nvs_close(handle);
    return err;
}

// Локальное обновление основного OnOff (pc). PRE_UPDATE отправит STATE.
// Если значение не изменилось, attribute::update не вызывает PRE_UPDATE,
// поэтому STATE отправляется явно (см. boot и agentHandleAgentState).
static esp_err_t agentSetPcState(bool on)
{
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    esp_matter_attr_val_t val = esp_matter_bool(on);
    gReportingLocalState = true;
    const esp_err_t err = attribute::update(gTvEndpointId, OnOff::Id, OnOff::Attributes::OnOff::Id, &val);
    gReportingLocalState = false;
    ESP_LOGI(TAG, "PC_STATE_REPORTED %s err=%d", on ? "ON" : "OFF", static_cast<int>(err));
    return err;
}

// STATE ON/OFF от агента (или legacy STATE ON/OFF): только обновляет pc,
// никогда не запускает MAIN_OFF и не будит ПК.
static void agentHandleAgentState(bool on, const char *source)
{
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    const int64_t now = agentNowMs();
    if (on) {
        gLastAgentOnMs = now;
        const bool wasPending = gPcPending;
        gPcPending = false;
        gWakeGeneration++;
        gWakeDeadlineMs = 0;
        gWakeNextRetryMs = 0;
        gWakeAttempt = 0;
        if (gWakeTimer != nullptr) {
            (void)esp_timer_stop(gWakeTimer);
        }
        if (!gPcOn) {
            ESP_LOGI(TAG, "AGENT_STATE ON source=%s", source);
            journalAdd(kJEvAgentState, "on=1|source=%s%s", source,
                       wasPending ? "|pending_cleared=1" : "");
            (void)agentSetPcState(true);
        } else if (wasPending) {
            // Подтверждение оптимистичного включения: pending снят, pc уже 1.
            ESP_LOGI(TAG, "AGENT_STATE ON source=%s pending_cleared=1", source);
            journalAdd(kJEvAgentState, "on=1|source=%s|pending_cleared=1", source);
            agentSendState();
        }
        // Иначе heartbeat: pc/pending не меняются, STATE не обязателен.
    } else {
        gLastAgentOnMs = 0;
        const bool wasPending = gPcPending;
        gPcPending = false;
        gWakeGeneration++;
        gWakeDeadlineMs = 0;
        gWakeNextRetryMs = 0;
        gWakeAttempt = 0;
        if (gWakeTimer != nullptr) {
            (void)esp_timer_stop(gWakeTimer);
        }
        if (gPcOn) {
            ESP_LOGI(TAG, "AGENT_STATE OFF source=%s", source);
            journalAdd(kJEvAgentState, "on=0|source=%s%s", source,
                       wasPending ? "|pending_cleared=1" : "");
            (void)agentSetPcState(false);
        } else if (wasPending) {
            // pc уже 0, но pending снят — сообщить актуальный снимок.
            journalAdd(kJEvAgentState, "on=0|source=%s|pending_cleared=1", source);
            agentSendState();
        }
    }
}

static void agentPostWake(bool wol, bool hid, bool test);
static bool agentPostWakeEx(bool wol, bool hid, bool test, uint8_t wolAttempt, uint32_t wakeGen);

// Команда On / Toggle-из-Off от контроллера (вызывается из user-callback ep1 до
// штатного обработчика): optimistic ON делает штатный OnOff; здесь — pending,
// lastOn, таймер 120 с и запуск WOL/HID в отдельной задаче.
static void agentHandleControllerOn()
{
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    if (gPcOn) {
        // ПК уже считается включённым: ничего не пробуждаем, pending не трогаем.
        return;
    }
    const int64_t now = agentNowMs();
    gLastAgentOnMs = now;
    gPcPending = true;
    gWakeGeneration++;
    gWakeDeadlineMs = now + static_cast<int64_t>(kAgentPendingTimeoutMs);
    if (gWakeTimer == nullptr) {
        // Без таймера pending не снять по времени: не оставляем его висеть
        // (pc вернёт heartbeat-таймаут, если агент так и не подтвердит).
        gPcPending = false;
        gWakeDeadlineMs = 0;
        ESP_LOGE(TAG, "WAKE_TIMER_MISSING");
    } else {
        (void)esp_timer_stop(gWakeTimer);
        const esp_err_t err = esp_timer_start_once(
            gWakeTimer, static_cast<uint64_t>(kAgentPendingTimeoutMs) * 1000ULL);
        if (err != ESP_OK) {
            gPcPending = false;
            gWakeDeadlineMs = 0;
            ESP_LOGE(TAG, "WAKE_TIMER_START_FAILED err=%d", static_cast<int>(err));
        }
    }
    // 0.7.7: первый повтор только WOL — через kAgentWolRetryIntervalMs
    // (планирует agentTickTimerCallback); HID и EV|WAKE остаются однократными.
    gWakeAttempt = 0;
    gWakeNextRetryMs = gPcPending ? (now + static_cast<int64_t>(kAgentWolRetryIntervalMs)) : 0;
    ESP_LOGI(TAG, "WAKE_START reason=cmd pending=%d", gPcPending ? 1 : 0);
    journalAdd(kJEvWakeStart, "reason=cmd|pending=%d", gPcPending ? 1 : 0);
    agentPostWake(true, true, false);
}

// Команда Off / Toggle-из-On от контроллера. Решение принимается по состоянию
// до команды (штатный обработчик ещё не выставил pc=0):
//   pc=0            -> ничего (повторный Off безопасен);
//   pending=1       -> отмена пробуждения, без MAIN_OFF;
//   pc=1, pending=0 -> MAIN_OFF sel=<выбранная лампа>.
static void agentHandleControllerOff()
{
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    if (!gPcOn) {
        return;
    }
    if (gPcPending) {
        gPcPending = false;
        gWakeGeneration++;
        gWakeDeadlineMs = 0;
        gWakeNextRetryMs = 0;
        gWakeAttempt = 0;
        if (gWakeTimer != nullptr) {
            (void)esp_timer_stop(gWakeTimer);
        }
        ESP_LOGI(TAG, "MAIN_OFF_CANCELLED pending=1");
        journalAdd(kJEvMainOffCancelled, "pending=1");
        return;
    }
    const uint16_t sel = agentSelectedLampEndpoint();
    const char *action = "unknown";
    if (gSelectedAction >= 0 && static_cast<size_t>(gSelectedAction) < kActionEndpointCount) {
        action = kActionEndpoints[gSelectedAction].action;
    }
    ESP_LOGI(TAG, "MAIN_OFF sel=%u action=%s", static_cast<unsigned>(sel), action);
    journalAdd(kJEvMainOff, "sel=%u|action=%s", static_cast<unsigned>(sel), action);
    agentSendMainOff(sel);
}

// Таймер 120 с: снять pending; если ПК так и не подтверждён (pc=1, lastOn
// старше 120 с) — вернуть pc в 0.
static void agentWakeTimerCallback(void *arg)
{
    (void)arg;
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    const int64_t now = agentNowMs();
    // M1: generation-check через deadline текущего pending. Устаревший callback
    // (успел новый On/новый pending) не снимает новый pending: его deadline ещё
    // впереди. Допуск 50 мс — на случай раннего срабатывания esp_timer.
    if (gWakeDeadlineMs != 0 && (now + 50) < gWakeDeadlineMs) {
        return;
    }
    const int64_t lastOnAge = (gLastAgentOnMs == 0)
                                  ? (static_cast<int64_t>(kAgentPendingTimeoutMs) + 1)
                                  : (now - gLastAgentOnMs);
    if (!gPcPending && !(gPcOn && lastOnAge >= static_cast<int64_t>(kAgentPendingTimeoutMs))) {
        // Устаревший callback, когда pending уже снят и pc не «просрочен».
        return;
    }
    gWakeGeneration++;
    gWakeNextRetryMs = 0;
    gWakeAttempt = 0;
    bool changed = false;
    if (gPcPending) {
        gPcPending = false;
        changed = true;
    }
    gWakeDeadlineMs = 0;
    if (gPcOn && lastOnAge >= static_cast<int64_t>(kAgentPendingTimeoutMs)) {
        ESP_LOGI(TAG, "WAKE_TIMEOUT age_ms=%lld", static_cast<long long>(lastOnAge));
        journalAdd(kJEvWakeTimeout, "age_ms=%lld|pc=0", static_cast<long long>(lastOnAge));
        gLastAgentOnMs = 0;
        (void)agentSetPcState(false);
    } else if (changed) {
        agentSendState();
    }
}

// ---- 0.7.4: репорт BasicInformation.SoftwareVersion подписанному контроллеру ------
// SoftwareVersion — read-only compile-time атрибут (ConfigurationManager); esp_matter::attribute::
// update его не меняет. После старта/OTA (обычный ребут) помечаем путь dirty через
// MatterReportingAttributeChangeCallback с (0, BasicInformation::Id,
// BasicInformation::Attributes::SoftwareVersion::Id) — ReportingEngine (MarkDirty -> SetDirty ->
// ScheduleRun) отправит ReportData подписчику (Яндекс подписан на 0x0009 и переподписывается
// после ребута). Вызов требует CHIP-стек-лока (assertChipStackLockedByCurrentThread в
// reporting.cpp) и исполняется в CHIP-задаче через PlatformMgr().ScheduleWork (как
// PAIR|OPEN/CLOSE в 0.7.3): callback исполняется под стек-локом CHIP-задачи, свой
// ScopedChipStackLock не берём. Планируем из agentTickTimerCallback (esp_timer, 1 с) по времени
// от старта Matter; попытки 10/25/45/75/120 с — на случай поздней переподписки контроллера;
// всего не более kFwReportMaxAttempts, каждая — один раз (битмаска), идемпотентно, старт не
// блокируется.
static constexpr uint32_t kFwReportMaxAttempts = 5;
static constexpr uint32_t kFwReportDelayMs[kFwReportMaxAttempts] = {10000, 25000, 45000, 75000,
                                                                   120000};
static uint32_t gFwReportMask = 0;        // бит i — попытка i уже запланирована
static int64_t gFwReportStartMs = 0;      // первый тик после gMatterStarted=true
static bool gFwReportNoFabricsLogged = false;

static void fwReportWorkCallback(intptr_t arg)
{
    const int attempt = static_cast<int>(arg);
    // CHIP-задача держит стек-лок при диспетчеризации work — свой лок не берём.
    MatterReportingAttributeChangeCallback(0, BasicInformation::Id,
                                           BasicInformation::Attributes::SoftwareVersion::Id);
    ESP_LOGI(TAG, "FW_REPORT attrs=SoftwareVersion attempt=%d err=0", attempt);
}

/* Вызывается из agentTickTimerCallback под ScopedChipStackLock. */
static void agentFwReportTickLocked()
{
    if (!gMatterStarted) {
        return;
    }
    const int64_t now = agentNowMs();
    if (gFwReportStartMs == 0) {
        gFwReportStartMs = now;
    }
    // Нет фабрик — подписчиков нет; попытки не тратим (после сопряжения контроллер получит
    // SoftwareVersion в начальном отчёте подписки; при появлении fabrics>0 в этом же boot
    // попытки продолжатся по расписанию).
    if (chip::Server::GetInstance().GetFabricTable().FabricCount() == 0) {
        if (!gFwReportNoFabricsLogged) {
            gFwReportNoFabricsLogged = true;
            ESP_LOGI(TAG, "FW_REPORT skipped reason=not_commissioned");
        }
        return;
    }
    for (uint32_t i = 0; i < kFwReportMaxAttempts; ++i) {
        const uint32_t bit = 1u << i;
        if ((gFwReportMask & bit) != 0) {
            continue;
        }
        if (now - gFwReportStartMs < static_cast<int64_t>(kFwReportDelayMs[i])) {
            continue;
        }
        gFwReportMask |= bit;
        const CHIP_ERROR err =
            PlatformMgr().ScheduleWork(fwReportWorkCallback, static_cast<intptr_t>(i + 1));
        if (err != CHIP_NO_ERROR) {
            ESP_LOGW(TAG, "FW_REPORT skipped reason=schedule_failed attempt=%u err=%ld",
                     static_cast<unsigned>(i + 1), static_cast<long>(err.AsInteger()));
        }
    }
}

// ---- 0.7.5 (F2): диагностика причины ребута донгла ----------------------------------
// F2: интермиттирующий ребут после успешного Wi-Fi join (2 из 6 первых добавлений; см.
// output\f2_first_wifi_join_report.md). Причина не доказана: panic/assert (стек CHIP 8192/canary,
// heap), INT WDT (300 мс) или brownout (порог 7 = 2,80 В). esp_reset_reason() читает причину
// последнего сброса из RTC (переживает ребут) и различает класс: PANIC / INT_WDT / BROWNOUT / SW.
// Ранние boot-логи CDC теряются (порт открывается службой позже), поэтому причину фиксируем:
//  - сразу на входе в app_main (phase=boot, обычно уходит в UART0);
//  - после esp_matter::start() (phase=started, after_start=…);
//  - в первых тиках 1/3/6/10 (RESET_REASON … tick=N);
//  - в каждой строке HEAP_FREE_NOW (GET от агента ~каждые 10 с): reset=<name> raw=<n>.
// Диагностика только читает RTC/логи; поведение, протокол и тайминги не меняются.
static esp_reset_reason_t gBootResetReason = ESP_RST_UNKNOWN;
static int gBootResetReasonAfterStart = -1;
static uint32_t gBootDiagTicks = 0;

static const char *resetReasonName(esp_reset_reason_t r)
{
    switch (r) {
    case ESP_RST_POWERON: return "POWERON";
    case ESP_RST_EXT: return "EXT";
    case ESP_RST_SW: return "SW";
    case ESP_RST_PANIC: return "PANIC";
    case ESP_RST_INT_WDT: return "INT_WDT";
    case ESP_RST_TASK_WDT: return "TASK_WDT";
    case ESP_RST_WDT: return "WDT";
    case ESP_RST_DEEPSLEEP: return "DEEPSLEEP";
    case ESP_RST_BROWNOUT: return "BROWNOUT";
    case ESP_RST_SDIO: return "SDIO";
    case ESP_RST_USB: return "USB";
    case ESP_RST_JTAG: return "JTAG";
    case ESP_RST_EFUSE: return "EFUSE";
    case ESP_RST_PWR_GLITCH: return "PWR_GLITCH";
    case ESP_RST_CPU_LOCKUP: return "CPU_LOCKUP";
    default: return "UNKNOWN";
    }
}

// Heartbeat-таймаут: раз в секунду; pc=1, pending=0 и lastOn старше 20 с ->
// pc=0 (служба упала/ПК завис). pending-ожидание не трогаем.
static void agentTickTimerCallback(void *arg)
{
    (void)arg;
    if (gProtoMutex == nullptr) {
        return;
    }
    // 0.7.7: события Wi-Fi/USB в журнал (поллинг переходов, 1 с).
    // Вызываем до CHIP-лока: esp_netif_get_ip_info/журнал не требуют CHIP-стек.
    journalPollWifi();
    journalPollUsb();
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    agentFwReportTickLocked();
    // 0.7.5 (F2): причина последнего сброса — в первых тиках (CDC открывается не сразу).
    gBootDiagTicks++;
    if (gBootDiagTicks == 1 || gBootDiagTicks == 3 || gBootDiagTicks == 6 || gBootDiagTicks == 10) {
        ESP_LOGI(TAG, "RESET_REASON %s raw=%d after_start=%d tick=%u", resetReasonName(gBootResetReason),
                 static_cast<int>(gBootResetReason), gBootResetReasonAfterStart,
                 static_cast<unsigned>(gBootDiagTicks));
    }
    // 0.7.7: в pending повторяем ТОЛЬКО WOL каждые ~10 с (HID и
    // EV|WAKE — один раз в начале). Уважаем wol_enabled; Off/STATE|ON/STATE|OFF/
    // WAKE_TIMEOUT снимают pending и обнуляют расписание. Проверка — до early-return
    // heartbeat (он при gPcPending не работает).
    if (gPcPending && gWakeNextRetryMs != 0 && gWakeDeadlineMs != 0) {
        const int64_t now = agentNowMs();
        if (now >= gWakeNextRetryMs && now < gWakeDeadlineMs) {
            if (gAgentCfg.wolEnabled) {
                const uint32_t attempt = gWakeAttempt + 1;
                if (agentPostWakeEx(true, false, false, static_cast<uint8_t>(attempt), gWakeGeneration)) {
                    gWakeAttempt = attempt;
                }
            }
            gWakeNextRetryMs = now + static_cast<int64_t>(kAgentWolRetryIntervalMs);
        }
    }
    if (!gPcOn || gPcPending || gLastAgentOnMs == 0) {
        return;
    }
    const int64_t age = agentNowMs() - gLastAgentOnMs;
    if (age > static_cast<int64_t>(kAgentHeartbeatTimeoutMs)) {
        ESP_LOGI(TAG, "HEARTBEAT_TIMEOUT age_ms=%lld", static_cast<long long>(age));
        journalAdd(kJEvHeartbeatTimeout, "age_ms=%lld", static_cast<long long>(age));
        gLastAgentOnMs = 0;
        (void)agentSetPcState(false);
    }
}

static bool agentPostWakeEx(bool wol, bool hid, bool test, uint8_t wolAttempt, uint32_t wakeGen)
{
    if (gWakeQueue == nullptr) {
        ESP_LOGE(TAG, "WAKE_QUEUE_MISSING");
        return false;
    }
    const WakeRequest req = {wol, hid, test, wolAttempt, wakeGen};
    if (xQueueSend(gWakeQueue, &req, 0) != pdTRUE) {
        ESP_LOGE(TAG, "WAKE_QUEUE_FULL");
        return false;
    }
    return true;
}

static void agentPostWake(bool wol, bool hid, bool test)
{
    (void)agentPostWakeEx(wol, hid, test, 0, 0);
}

// Wake-on-LAN: magic packet 102 Б (6x0xFF + 16xMAC), UDP порты 9 и 7, адреса
// 255.255.255.255 и subnet broadcast, 3 раунда с паузой 200 мс.
// 0.7.7: результат (sent/failed/ip/error) возвращается вызывающему для
// журнала; WOL_DONE логируется как раньше (повторы логирует agentWakeTask).
struct WolResult {
    int sent;
    int failed;
    char ip[16];
    const char *error;
};

static bool agentSendWol(const AgentConfig &cfg, WolResult *result)
{
    WolResult res;
    memset(&res, 0, sizeof(res));
    snprintf(res.ip, sizeof(res.ip), "0.0.0.0");
    res.error = "";
    if (result != nullptr) {
        *result = res;
    }
    if (!cfg.hasMac) {
        ESP_LOGW(TAG, "WAKE_NO_MAC");
        if (result != nullptr) {
            result->error = "no_mac";
        }
        return false;
    }
    esp_netif_t *netif = esp_netif_get_handle_from_ifkey("WIFI_STA_DEF");
    esp_netif_ip_info_t ipInfo;
    memset(&ipInfo, 0, sizeof(ipInfo));
    if (netif == nullptr || esp_netif_get_ip_info(netif, &ipInfo) != ESP_OK || ipInfo.ip.addr == 0) {
        ESP_LOGW(TAG, "WAKE_NO_IP");
        if (result != nullptr) {
            result->error = "no_ip";
        }
        return false;
    }
    char ipstr[16];
    snprintf(ipstr, sizeof(ipstr), "%u.%u.%u.%u", static_cast<unsigned>(ipInfo.ip.addr & 0xFF),
             static_cast<unsigned>((ipInfo.ip.addr >> 8) & 0xFF),
             static_cast<unsigned>((ipInfo.ip.addr >> 16) & 0xFF),
             static_cast<unsigned>((ipInfo.ip.addr >> 24) & 0xFF));
    if (result != nullptr) {
        snprintf(result->ip, sizeof(result->ip), "%s", ipstr);
    }
    uint8_t packet[102];
    memset(packet, 0xFF, 6);
    for (int i = 0; i < 16; ++i) {
        memcpy(packet + 6 + i * 6, cfg.wolMac, 6);
    }
    uint32_t addrs[2] = {0xFFFFFFFFu, 0};
    size_t addrCount = 1;
    const uint32_t subnet = (ipInfo.ip.addr & ipInfo.netmask.addr) | ~ipInfo.netmask.addr;
    if (subnet != 0xFFFFFFFFu) {
        addrs[addrCount++] = subnet;
    }
    const uint16_t ports[2] = {9, 7};
    const int fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (fd < 0) {
        ESP_LOGW(TAG, "WAKE_SOCKET_FAILED errno=%d", errno);
        if (result != nullptr) {
            result->error = "socket";
        }
        return false;
    }
    const int one = 1;
    (void)setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &one, sizeof(one));
    int sent = 0;
    int failed = 0;
    for (int round = 0; round < 3; ++round) {
        for (size_t a = 0; a < addrCount; ++a) {
            for (size_t p = 0; p < 2; ++p) {
                struct sockaddr_in dst;
                memset(&dst, 0, sizeof(dst));
                dst.sin_family = AF_INET;
                dst.sin_port = htons(ports[p]);
                dst.sin_addr.s_addr = addrs[a];
                const ssize_t n = sendto(fd, packet, sizeof(packet), 0,
                                         reinterpret_cast<struct sockaddr *>(&dst), sizeof(dst));
                if (n == static_cast<ssize_t>(sizeof(packet))) {
                    ++sent;
                } else {
                    ++failed;
                }
            }
        }
        if (round < 2) {
            vTaskDelay(pdMS_TO_TICKS(200));
        }
    }
    close(fd);
    if (result != nullptr) {
        result->sent = sent;
        result->failed = failed;
        result->error = (sent > 0) ? "" : "send_failed";
    }
    ESP_LOGI(TAG,
             "WOL_DONE mac=%02X%02X%02X%02X%02X%02X ip=%s ports=9,7 rounds=3 packets_sent=%d "
             "packets_failed=%d",
             cfg.wolMac[0], cfg.wolMac[1], cfg.wolMac[2], cfg.wolMac[3], cfg.wolMac[4], cfg.wolMac[5],
             ipstr, sent, failed);
    return sent > 0;
}

// Этап B: HID через TinyUSB composite (report ID 1 — клавиатура, 2 — мышь).
// Gating — только tud_mounted() (usb_link_mounted), не DTR/RTS.
static bool agentHidMounted()
{
    return usb_link_mounted();
}

static bool agentSendHidPulse(const AgentConfig &cfg)
{
    if (!agentHidMounted()) {
        ESP_LOGW(TAG, "WAKE_HID_UNAVAILABLE");
        return false;
    }
    bool mounted = false;
    const bool sent = usb_link_hid_pulse(cfg.hidKey, &mounted);
    ESP_LOGI(TAG, "HID_PULSE key=%s sent=%d", agentHidKeyName(cfg.hidKey), sent ? 1 : 0);
    return sent;
}

// Отдельная задача пробуждения: WOL/HID не блокируют Matter-callback.
// reason=cmd уважает wol_enabled/hid_enabled; reason=test (TEST WOL/HID) — нет.
// 0.7.7: запрос с wolAttempt>0 — повтор WOL в pending: только WOL,
// без HID и без EV|WAKE; если pending уже снят (Off/STATE|ON/таймаут) или
// wol_enabled=0 — повтор пропускается.
static void agentWakeTask(void *arg)
{
    (void)arg;
    WakeRequest req;
    while (true) {
        if (xQueueReceive(gWakeQueue, &req, portMAX_DELAY) != pdTRUE) {
            continue;
        }
        AgentConfig cfg;
        bool pending = false;
        uint32_t gen = 0;
        {
            esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
            cfg = gAgentCfg;
            pending = gPcPending;
            gen = gWakeGeneration;
        }
        if (req.wolAttempt > 0) {
            if (!pending) {
                ESP_LOGI(TAG, "WOL_RETRY_SKIP attempt=%u reason=not_pending",
                         static_cast<unsigned>(req.wolAttempt));
                continue;
            }
            if (gen != req.wakeGen) {
                ESP_LOGI(TAG, "WOL_RETRY_SKIP attempt=%u reason=stale_generation",
                         static_cast<unsigned>(req.wolAttempt));
                continue;
            }
            if (!cfg.wolEnabled) {
                ESP_LOGI(TAG, "WOL_RETRY_SKIP attempt=%u reason=wol_disabled",
                         static_cast<unsigned>(req.wolAttempt));
                continue;
            }
            WolResult wr;
            const bool retrySent = agentSendWol(cfg, &wr);
            ESP_LOGI(TAG, "WOL_RETRY attempt=%u sent=%d failed=%d ip=%s err=%s",
                     static_cast<unsigned>(req.wolAttempt), wr.sent, wr.failed, wr.ip,
                     wr.error[0] != '\0' ? wr.error : "none");
            journalAdd(kJEvWol, "sent=%d|failed=%d|retry=1|try=%u|ip=%s%s%s", wr.sent, wr.failed,
                       static_cast<unsigned>(req.wolAttempt), wr.ip,
                       wr.error[0] != '\0' ? "|err=" : "", wr.error);
            (void)retrySent;
            continue;
        }
        const bool wantWol = req.wol && (req.test || cfg.wolEnabled);
        const bool wantHid = req.hid && (req.test || cfg.hidEnabled);
        WolResult wr;
        memset(&wr, 0, sizeof(wr));
        snprintf(wr.ip, sizeof(wr.ip), "0.0.0.0");
        wr.error = "";
        const bool wolSent = wantWol ? agentSendWol(cfg, &wr) : false;
        if (wantWol) {
            // retry=0 — первый WOL (или TEST); повторы идут веткой выше.
            journalAdd(kJEvWol, "sent=%d|failed=%d|retry=0|ip=%s%s%s%s", wr.sent, wr.failed, wr.ip,
                       req.test ? "|test=1" : "", wr.error[0] != '\0' ? "|err=" : "", wr.error);
        }
        const bool hidMounted = agentHidMounted();
        const bool hidSent = wantHid ? agentSendHidPulse(cfg) : false;
        if (wantHid) {
            journalAdd(kJEvHid, "sent=%d|mounted=%d|unavail=%d|key=%s|test=%d", hidSent ? 1 : 0,
                       hidMounted ? 1 : 0, hidMounted ? 0 : 1, agentHidKeyName(cfg.hidKey),
                       req.test ? 1 : 0);
        }
        ESP_LOGI(TAG, "WAKE wol=%d hid=%d hid_mounted=%d reason=%s wol_sent=%d hid_sent=%d",
                 wantWol ? 1 : 0, wantHid ? 1 : 0, hidMounted ? 1 : 0, req.test ? "test" : "cmd",
                 wolSent ? 1 : 0, hidSent ? 1 : 0);
        journalAdd(kJEvWake, "wol=%d|hid=%d|mounted=%d|reason=%s", wolSent ? 1 : 0, hidSent ? 1 : 0,
                   hidMounted ? 1 : 0, req.test ? "test" : "cmd");
        agentSendEvWake(wolSent, hidSent, hidMounted, req.test);
        if (wolSent || hidSent) {
            led_status_pulse_wake();
        }
    }
}

// 0.6.0: определён ниже (после helper'ов сброса); таймер создаётся здесь.
static void agentResetTimerCallback(void *arg);

static void agentInitRuntime()
{
    // 0.6.0: таймер отложенного ребута после @A|RESET|ok.
    esp_timer_create_args_t resetArgs = {};
    resetArgs.callback = agentResetTimerCallback;
    resetArgs.arg = nullptr;
    resetArgs.dispatch_method = ESP_TIMER_TASK;
    resetArgs.name = "agent_reset";
    resetArgs.skip_unhandled_events = true;
    const esp_err_t resetCreateErr = esp_timer_create(&resetArgs, &gResetTimer);
    if (resetCreateErr != ESP_OK) {
        ESP_LOGE(TAG, "AGENT_RESET_TIMER_CREATE_FAILED err=%d", static_cast<int>(resetCreateErr));
    }
    gProtoMutex = xSemaphoreCreateMutex();
    gPairWorkMutex = xSemaphoreCreateMutex();
    gPairWorkDone = xSemaphoreCreateBinary();
    gWakeQueue = xQueueCreate(4, sizeof(WakeRequest));
    if (gProtoMutex == nullptr || gWakeQueue == nullptr || gPairWorkMutex == nullptr ||
        gPairWorkDone == nullptr) {
        ESP_LOGE(TAG, "AGENT_INIT_FAILED mutex=%d queue=%d pair_mutex=%d pair_done=%d",
                 gProtoMutex != nullptr, gWakeQueue != nullptr, gPairWorkMutex != nullptr,
                 gPairWorkDone != nullptr);
    }
    esp_timer_create_args_t wakeArgs = {};
    wakeArgs.callback = agentWakeTimerCallback;
    wakeArgs.arg = nullptr;
    wakeArgs.dispatch_method = ESP_TIMER_TASK;
    wakeArgs.name = "agent_wake";
    wakeArgs.skip_unhandled_events = true;
    esp_err_t err = esp_timer_create(&wakeArgs, &gWakeTimer);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "AGENT_WAKE_TIMER_CREATE_FAILED err=%d", static_cast<int>(err));
    }
    esp_timer_create_args_t tickArgs = {};
    tickArgs.callback = agentTickTimerCallback;
    tickArgs.arg = nullptr;
    tickArgs.dispatch_method = ESP_TIMER_TASK;
    tickArgs.name = "agent_tick";
    tickArgs.skip_unhandled_events = true;
    err = esp_timer_create(&tickArgs, &gTickTimer);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "AGENT_TICK_TIMER_CREATE_FAILED err=%d", static_cast<int>(err));
    }
    if (xTaskCreate(agentWakeTask, "agent_wake", 6144, nullptr, 4, nullptr) != pdPASS) {
        ESP_LOGE(TAG, "AGENT_WAKE_TASK_CREATE_FAILED");
    }
    // 0.7.7: выдача журнала — отдельная задача (стек 3072 из heap),
    // чтобы темп 1 строка/~20 мс не задерживал WOL/HID и не блокировал Matter.
    if (xTaskCreate(agentJournalTask, "agent_journal", 3072, nullptr, 3, &gJournalTask) != pdPASS) {
        gJournalTask = nullptr;
        ESP_LOGE(TAG, "AGENT_JOURNAL_TASK_CREATE_FAILED");
    }
}

static void agentStartTicker()
{
    if (gTickTimer == nullptr) {
        return;
    }
    const esp_err_t err =
        esp_timer_start_periodic(gTickTimer, static_cast<uint64_t>(kAgentTickMs) * 1000ULL);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "AGENT_TICK_START_FAILED err=%d", static_cast<int>(err));
    }
}

// Поле "KEY=value" в кадре: возвращает value или nullptr.
static const char *agentFieldValue(const char *field, const char *key)
{
    const size_t keyLen = strlen(key);
    if (strncasecmp(field, key, keyLen) == 0 && field[keyLen] == '=') {
        return field + keyLen + 1;
    }
    return nullptr;
}

// CONFIG: поля опциональны, неизвестные игнорируются; при ошибке — ERR и
// прежняя конфигурация не меняется. Сохранение в NVS — до ответа CONFIG|ok.
static void agentHandleConfigCommand(char **fields, size_t fieldCount)
{
    AgentConfig next;
    {
        esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
        next = gAgentCfg;
    }
    for (size_t i = 2; i < fieldCount; ++i) {
        const char *f = fields[i];
        const char *v = agentFieldValue(f, "WOL_MAC");
        if (v != nullptr) {
            uint8_t mac[6];
            if (!agentParseMac(v, mac)) {
                agentSendErr("CONFIG", "bad_mac");
                return;
            }
            bool any = false;
            for (size_t b = 0; b < sizeof(mac); ++b) {
                if (mac[b] != 0) {
                    any = true;
                    break;
                }
            }
            if (any) {
                memcpy(next.wolMac, mac, sizeof(mac));
                next.hasMac = true;
            } else {
                // M3: нулевой MAC — не цель WOL; трактуем как «MAC не задан».
                memset(next.wolMac, 0, sizeof(next.wolMac));
                next.hasMac = false;
            }
            continue;
        }
        v = agentFieldValue(f, "HID_KEY");
        if (v != nullptr) {
            uint8_t key = kAgentHidSpace;
            if (!agentParseHidKey(v, key)) {
                agentSendErr("CONFIG", "bad_key");
                return;
            }
            next.hidKey = key;
            continue;
        }
        v = agentFieldValue(f, "WOL_ENABLED");
        if (v != nullptr) {
            if (strcmp(v, "0") == 0) {
                next.wolEnabled = false;
            } else if (strcmp(v, "1") == 0) {
                next.wolEnabled = true;
            } else {
                agentSendErr("CONFIG", "bad_arg");
                return;
            }
            continue;
        }
        v = agentFieldValue(f, "HID_ENABLED");
        if (v != nullptr) {
            if (strcmp(v, "0") == 0) {
                next.hidEnabled = false;
            } else if (strcmp(v, "1") == 0) {
                next.hidEnabled = true;
            } else {
                agentSendErr("CONFIG", "bad_arg");
                return;
            }
            continue;
        }
        // Неизвестные поля/события получатель игнорирует (proto=2).
    }
    esp_err_t err;
    {
        esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
        err = agentSaveConfig(next);
        if (err == ESP_OK) {
            gAgentCfg = next;
        }
    }
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "AGENT_CONFIG save failed err=%d", static_cast<int>(err));
        agentSendErr("CONFIG", "not_ready");
        return;
    }
    char mac[16];
    agentFormatMac(next, mac, sizeof(mac));
    ESP_LOGI(TAG, "AGENT_CONFIG saved mac=%s hid=%s wol_enabled=%d hid_enabled=%d", mac,
             agentHidKeyName(next.hidKey), next.wolEnabled ? 1 : 0, next.hidEnabled ? 1 : 0);
    agentSendConfigOk();
}

// 0.5.0: selectAction определён ниже (после обработчика протокола), но
// нужен уже в agentHandleProtocolLineEx для @A|SELECT|sel=<4|5|6>.
static esp_err_t selectAction(int index, const char *source);

// Источник @A|-строки (0.4.0): физический USB CDC или аутентифицированный TCP.
enum AgentLinkSource : uint8_t { AGENT_SRC_USB = 0, AGENT_SRC_TCP = 1 };

// 0.6.0: @A|PAIR / @A|RESET — определены ниже (после factory reset helper'ов).
static void agentHandlePairCommand(char **fields, size_t fieldCount);
static void agentHandleResetCommand(char **fields, size_t fieldCount, AgentLinkSource src);

// Разбор строки протокола @A|... (line уже без \n; изменяется strtok_r).
// src различает USB и TCP: PROVISION — только USB; OTA — только USB; AUTH — только
// транспортный уровень alice_net (сюда не форвардится).
static void agentHandleProtocolLineEx(char *line, AgentLinkSource src)
{
    char *fields[24];
    size_t fieldCount = 0;
    char *save = nullptr;
    for (char *tok = strtok_r(line, "|", &save); tok != nullptr && fieldCount < 24;
         tok = strtok_r(nullptr, "|", &save)) {
        fields[fieldCount++] = tok;
    }
    if (fieldCount < 2 || strcmp(fields[0], "@A") != 0) {
        ESP_LOGW(TAG, "SERIAL_UNKNOWN command");
        return;
    }
    const char *cmd = fields[1];
    // 0.7.0: @A|OTA|… по TCP обрабатывается в agentHandleNetLine (до Ex) через
    // ota_update_submit_line_net; по USB — в handleSerialLine. Сюда OTA-строки не попадают.
    if (strcmp(cmd, "HELLO") == 0) {
        // 0.7.7: capability журнала — только из HELLO этого подключения.
        // Агент 0.7.14 шлёт "@A|HELLO|agent=<ver>|journal=1"; старый 0.7.13 поля не
        // имеет → journal=0, журнал ему не отдаётся.
        bool journalCap = false;
        for (size_t i = 2; i < fieldCount; ++i) {
            const char *v = agentFieldValue(fields[i], "agent");
            if (v != nullptr) {
                ESP_LOGI(TAG, "AGENT_HELLO agent=%s", v);
            }
            const char *j = agentFieldValue(fields[i], "journal");
            if (j != nullptr) {
                journalCap = (strcmp(j, "1") == 0);
            }
        }
        agentSendHello();
        agentSendState();
        // 0.7.8: сначала отвечаем HELLO+STATE, и только затем выставляем
        // capability и запускаем выдачу (journalHandleHello/notify). Иначе JOURNAL мог
        // попасть в канал раньше HELLO/STATE (гонка handshake) и первая строка терялась
        // у агента после reconnect/resume; теперь порядок в TX-очереди: HELLO → STATE →
        // JOURNAL, без таймеров/задержек.
        journalHandleHello(src == AGENT_SRC_USB, journalCap);
    } else if (strcmp(cmd, "GET") == 0) {
        // Диагностика: свободный heap после старта (ранние CDC-логи при
        // переподключении USB теряются, поэтому по GET видно фактический heap).
        // 0.7.5 (F2): причина последнего сброса видна и в периодическом GET (~10 с).
        ESP_LOGI(TAG, "HEAP_FREE_NOW %u reset=%s raw=%d", static_cast<unsigned>(esp_get_free_heap_size()),
                 resetReasonName(gBootResetReason), static_cast<int>(gBootResetReason));
        agentSendHello();
        agentSendState();
        // 0.7.7: после ACK-таймаута повтор выдачи — по следующему GET
        // (если агент этого подключения поддерживает журнал; иначе no-op).
        journalRequestDelivery();
    } else if (strcmp(cmd, "JOURNAL") == 0) {
        // 0.7.7: @A|JOURNAL|ACK|last_seq=<n> — подтверждение батча.
        // ACK без ожидающего батча или с битым last_seq игнорируется (журнал не чистим).
        if (fieldCount >= 3 && strcmp(fields[2], "ACK") == 0) {
            bool haveSeq = false;
            uint32_t seqVal = 0;
            for (size_t i = 3; i < fieldCount; ++i) {
                const char *v = agentFieldValue(fields[i], "last_seq");
                if (v == nullptr) {
                    continue;
                }
                char *end = nullptr;
                const unsigned long long parsed = strtoull(v, &end, 10);
                if (end == v || *end != '\0' || parsed > 0xFFFFFFFFULL) {
                    ESP_LOGW(TAG, "JOURNAL_ACK bad_arg");
                    return;
                }
                seqVal = static_cast<uint32_t>(parsed);
                haveSeq = true;
                break;
            }
            if (!haveSeq) {
                ESP_LOGW(TAG, "JOURNAL_ACK bad_arg");
                return;
            }
            journalHandleAck(seqVal);
        } else {
            ESP_LOGI(TAG, "JOURNAL_UNKNOWN sub=%s", fieldCount >= 3 ? fields[2] : "-");
        }
    } else if (strcmp(cmd, "STATE") == 0) {
        if (fieldCount < 3) {
            agentSendErr("STATE", "bad_arg");
            return;
        }
        if (strcmp(fields[2], "ON") == 0) {
            agentHandleAgentState(true, "agent");
        } else if (strcmp(fields[2], "OFF") == 0) {
            agentHandleAgentState(false, "agent");
        } else {
            agentSendErr("STATE", "bad_arg");
        }
    } else if (strcmp(cmd, "SELECT") == 0) {
        // 0.5.0: выбор режима из агента: @A|SELECT|sel=<4|5|6>
        // (4=hibernate, 5=sleep, 6=shutdown — action-эндпоинты ep4–ep6, индексы 0..2).
        // Разрешено по USB и по аутентифицированному TCP (Wi‑Fi): выбор безопасен,
        // не USB-only. НЕ MAIN_OFF/PC_ACTION: pc/pending не трогаем, ПК не
        // выключаем/не будим. Единая функция selectAction(index, "agent") держит
        // инвариант «ровно один ON», снимает отложенные таймеры, обновляет
        // ModeSelect.CurrentMode (NONVOLATILE) и логирует
        // ACTION_SELECT <action> source=agent already=<0|1>.
        // Ответ: @A|SELECT|ok|sel=<ep>; STATE уходит из selectAction ДО этого
        // ответа (порядок STATE → SELECT|ok; агент принимает оба в любом порядке).
        // Ошибки: bad_arg (нет/неверный/противоречивый sel), not_ready
        // (action-эндпоинты ещё не созданы), internal (ошибка обновления Matter).
        bool haveSel = false;
        int sel = 0;
        for (size_t i = 2; i < fieldCount; ++i) {
            const char *v = agentFieldValue(fields[i], "sel");
            if (v == nullptr) {
                continue;
            }
            char *end = nullptr;
            const long parsed = strtol(v, &end, 10);
            if (end == v || *end != '\0' || parsed < 4 || parsed > 6) {
                agentSendErr("SELECT", "bad_arg");
                return;
            }
            if (haveSel && sel != static_cast<int>(parsed)) {
                agentSendErr("SELECT", "bad_arg");
                return;
            }
            sel = static_cast<int>(parsed);
            haveSel = true;
        }
        if (!haveSel) {
            agentSendErr("SELECT", "bad_arg");
            return;
        }
        // Индекс берём по фактическому id эндпоинта (4/5/6): до создания
        // эндпоинтов (ранний boot/ошибка инициализации) — not_ready.
        const int selIndex = actionIndexForEndpoint(static_cast<uint16_t>(sel));
        if (selIndex < 0) {
            ESP_LOGW(TAG, "AGENT_SELECT not_ready sel=%d", sel);
            agentSendErr("SELECT", "not_ready");
            return;
        }
        const esp_err_t selErr = selectAction(selIndex, "agent");
        if (selErr != ESP_OK) {
            ESP_LOGW(TAG, "AGENT_SELECT_FAILED sel=%d err=%d", sel, static_cast<int>(selErr));
            agentSendErr("SELECT", selErr == ESP_ERR_INVALID_ARG ? "bad_arg" : "internal");
            return;
        }
        char selAck[48];
        snprintf(selAck, sizeof(selAck), "@A|SELECT|ok|sel=%d", sel);
        agentProtocolWriteLine(selAck);
    } else if (strcmp(cmd, "PAIR") == 0) {
        // 0.6.0: статус сопряжения/окно. Доступно по USB и AUTH-TCP.
        agentHandlePairCommand(fields, fieldCount);
    } else if (strcmp(cmd, "RESET") == 0) {
        // 0.6.0: сброс сопряжения (USB и AUTH-TCP) / полный сброс (только USB).
        agentHandleResetCommand(fields, fieldCount, src);
    } else if (strcmp(cmd, "CONFIG") == 0) {
        agentHandleConfigCommand(fields, fieldCount);
    } else if (strcmp(cmd, "PROVISION") == 0) {
        // Провижининг Wi-Fi-токена: ТОЛЬКО по USB (физически доверенный
        // канал). По TCP — ERR usb_only; токен не логируется/не возвращается.
        if (src != AGENT_SRC_USB) {
            agentSendErr("PROVISION", "usb_only");
            return;
        }
        const char *tokenHex = nullptr;
        bool clear = false;
        for (size_t i = 2; i < fieldCount; ++i) {
            const char *v = agentFieldValue(fields[i], "TOKEN");
            if (v != nullptr) {
                tokenHex = v;
                continue;
            }
            v = agentFieldValue(fields[i], "CLEAR");
            if (v != nullptr && strcmp(v, "1") == 0) {
                clear = true;
            }
        }
        if (tokenHex != nullptr) {
            // TOKEN имеет приоритет над CLEAR (если переданы оба).
            const esp_err_t terr = alice_net_set_token_hex(tokenHex);
            if (terr == ESP_ERR_INVALID_ARG) {
                agentSendErr("PROVISION", "bad_token");
                return;
            }
            if (terr != ESP_OK) {
                agentSendErr("PROVISION", "not_ready");
                return;
            }
        } else if (clear) {
            if (alice_net_erase_token() != ESP_OK) {
                agentSendErr("PROVISION", "not_ready");
                return;
            }
        } else {
            agentSendErr("PROVISION", "bad_arg");
            return;
        }
        char ack[64];
        snprintf(ack, sizeof(ack), "@A|PROVISION|ok|net=1|net_ver=1|token=%d",
                 alice_net_token_configured() ? 1 : 0);
        agentProtocolWriteLine(ack);
    } else if (strcmp(cmd, "AUTH") == 0) {
        // AUTH — только транспортный уровень TCP (alice_net); в прикладной протокол
        // не форвардится (по USB/повторно — ERR bad_arg).
        agentSendErr("AUTH", "bad_arg");
    } else if (strcmp(cmd, "DISC") == 0) {
        // Discovery — только UDP (alice_net); здесь игнорируем.
    } else if (strcmp(cmd, "TEST") == 0) {
        if (fieldCount < 3) {
            agentSendErr("TEST", "bad_arg");
            return;
        }
        if (strcmp(fields[2], "WOL") == 0) {
            agentPostWake(true, false, true);
        } else if (strcmp(fields[2], "HID") == 0) {
            agentPostWake(false, true, true);
        } else {
            agentSendErr("TEST", "bad_arg");
        }
    } else {
        agentSendErr(cmd, "unknown_cmd");
    }
}

// USB-источник (handleSerialLine): прежнее имя/поведение.
static void agentHandleProtocolLine(char *line)
{
    agentHandleProtocolLineEx(line, AGENT_SRC_USB);
}

// TCP-источник (alice_net, после AUTH). 0.7.0: OTA по Wi‑Fi — те же @A|OTA|…
// кадры, что по USB, через общую очередь/задачу `ota`; OTA-строки перехватываем ДО
// agentHandleProtocolLineEx (он делает strtok_r и портит строку с base64). Только после
// AUTH (alice_net форвардит лишь AUTH_OK) и только когда USB не активен (usb_priority:
// при USB mounted TCP-клиент закрывается/отклоняется в alice_net). PROVISION — в Ex.
// 0.7.1 (m1b): эпоха TCP-клиента фиксируется в ota_update_submit_line_net.
static void agentHandleNetLine(char *line)
{
    if (strncmp(line, "@A|OTA|", 7) == 0) {
        if (!ota_update_submit_line_net(line)) {
            agentProtocolWriteLine("@A|OTA|ERR|code=unavailable");
        }
        return;
    }
    agentHandleProtocolLineEx(line, AGENT_SRC_TCP);
}

static esp_err_t app_attribute_update_cb(attribute::callback_type_t type, uint16_t endpoint_id,
                                         uint32_t cluster_id, uint32_t attribute_id,
                                         esp_matter_attr_val_t *val, void *priv_data)
{
    (void)priv_data;
    if (type != attribute::PRE_UPDATE) {
        return ESP_OK;
    }

    if (endpoint_id == gTvEndpointId && cluster_id == OnOff::Id &&
        attribute_id == OnOff::Attributes::OnOff::Id) {
        // pc всегда следует за атрибутом ep1: optimistic On от контроллера,
        // локальные исправления (агент/таймауты) и boot-сброс проходят здесь.
        gPcOn = val->val.b;
        if (!gReportingLocalState) {
            // Команда приложения (On/Off).
            ESP_LOGI(TAG, "ALICE_STATE %s", val->val.b ? "ON" : "OFF");
        }
        agentSendState();
    } else if (endpoint_id == gTvEndpointId && cluster_id == MediaPlayback::Id) {
        ESP_LOGI(TAG, "MEDIA_ATTR cluster=0x%04X attr=0x%04X value=%u",
                 static_cast<unsigned>(cluster_id), static_cast<unsigned>(attribute_id),
                 static_cast<unsigned>(val->val.u8));
    } else if (endpoint_id == gModeSelectEndpointId && cluster_id == ModeSelect::Id &&
               attribute_id == ModeSelect::Attributes::CurrentMode::Id) {
        ESP_LOGI(TAG, "MODE_SELECT_ATTR mode=%u", static_cast<unsigned>(val->val.u8));
    } else if (cluster_id == OnOff::Id && attribute_id == OnOff::Attributes::OnOff::Id &&
               actionIndexForEndpoint(endpoint_id) >= 0) {
        const int action = actionIndexForEndpoint(endpoint_id);
        ESP_LOGI(TAG, "ACTION_STATE %s %s", kActionEndpoints[action].action,
                 val->val.b ? "ON" : "OFF");
    }
    return ESP_OK;
}

static esp_err_t app_identification_cb(identification::callback_type_t type, uint16_t endpoint_id,
                                       uint8_t effect_id, uint8_t effect_variant, void *priv_data)
{
    (void)endpoint_id;
    (void)effect_id;
    (void)effect_variant;
    (void)priv_data;
    ESP_LOGI(TAG, "IDENTIFY type=%u", static_cast<unsigned>(type));
    return ESP_OK;
}

// KeypadInput: штатный делегат esp-matter. Команда SendKey логируется и
// подтверждается; реальное действие на ПК подключит будущий агент Windows.
class AliceKeypadInputDelegate final : public KeypadInput::Delegate
{
public:
    void HandleSendKey(chip::app::CommandResponseHelper<KeypadInput::Commands::SendKeyResponse::Type> &helper,
                       const KeypadInput::CECKeyCodeEnum &keyCode) override
    {
        ESP_LOGI(TAG, "KEYPAD_CMD code=0x%02X", static_cast<unsigned>(keyCode));
        KeypadInput::Commands::SendKeyResponse::Type response;
        response.status = KeypadInput::StatusEnum::kSuccess;
        helper.Success(response);
    }

    uint32_t GetFeatureMap(chip::EndpointId) override
    {
        return 0;
    }
};

static AliceKeypadInputDelegate gKeypadInputDelegate;

// MediaPlayback: высокоуровневой обёртки в esp-matter 1.5.1 нет. Кластер,
// атрибуты и команды создаём низкоуровневым API и сами обновляем CurrentState.
static esp_err_t mediaPlaybackCommandCallback(const chip::app::ConcreteCommandPath &commandPath,
                                              chip::TLV::TLVReader &tlvData, void *opaquePtr)
{
    (void)tlvData;
    auto *handler = static_cast<chip::app::CommandHandler *>(opaquePtr);
    uint8_t newState = gPlaybackState;
    const char *name = "unknown";

    switch (commandPath.mCommandId) {
    case MediaPlayback::Commands::Play::Id:
        name = "play";
        newState = static_cast<uint8_t>(MediaPlayback::PlaybackStateEnum::kPlaying);
        break;
    case MediaPlayback::Commands::Pause::Id:
        name = "pause";
        newState = static_cast<uint8_t>(MediaPlayback::PlaybackStateEnum::kPaused);
        break;
    case MediaPlayback::Commands::Stop::Id:
        name = "stop";
        newState = static_cast<uint8_t>(MediaPlayback::PlaybackStateEnum::kNotPlaying);
        break;
    case MediaPlayback::Commands::StartOver::Id:
        name = "start_over";
        newState = static_cast<uint8_t>(MediaPlayback::PlaybackStateEnum::kPlaying);
        break;
    case MediaPlayback::Commands::Previous::Id:
        name = "previous";
        break;
    case MediaPlayback::Commands::Next::Id:
        name = "next";
        break;
    case MediaPlayback::Commands::Rewind::Id:
        name = "rewind";
        break;
    case MediaPlayback::Commands::FastForward::Id:
        name = "fast_forward";
        break;
    case MediaPlayback::Commands::SkipBackward::Id:
        name = "skip_backward";
        break;
    case MediaPlayback::Commands::SkipForward::Id:
        name = "skip_forward";
        break;
    case MediaPlayback::Commands::Seek::Id:
        name = "seek";
        break;
    default:
        break;
    }

    ESP_LOGI(TAG, "MEDIA_CMD %s (id=0x%02X)", name,
             static_cast<unsigned>(commandPath.mCommandId));

    if (newState != gPlaybackState) {
        gPlaybackState = newState;
        esp_matter_attr_val_t val = esp_matter_enum8(gPlaybackState);
        esp_err_t err = attribute::update(gTvEndpointId, MediaPlayback::Id,
                                          MediaPlayback::Attributes::CurrentState::Id, &val);
        ESP_LOGI(TAG, "MEDIA_STATE %s err=%d", name, static_cast<int>(err));
    }

    if (handler != nullptr) {
        MediaPlayback::Commands::PlaybackResponse::Type response;
        response.status = MediaPlayback::StatusEnum::kSuccess;
        chip::app::CommandResponseHelper<MediaPlayback::Commands::PlaybackResponse::Type> helper(
            handler, commandPath);
        helper.Success(response);
    }
    return ESP_OK;
}

static void createMediaPlaybackCommands(cluster_t *cluster)
{
    const uint32_t commandIds[] = {
        MediaPlayback::Commands::Play::Id,
        MediaPlayback::Commands::Pause::Id,
        MediaPlayback::Commands::Stop::Id,
        MediaPlayback::Commands::StartOver::Id,
        MediaPlayback::Commands::Previous::Id,
        MediaPlayback::Commands::Next::Id,
        MediaPlayback::Commands::Rewind::Id,
        MediaPlayback::Commands::FastForward::Id,
        MediaPlayback::Commands::SkipBackward::Id,
        MediaPlayback::Commands::SkipForward::Id,
        MediaPlayback::Commands::Seek::Id,
    };
    for (uint32_t id : commandIds) {
        if (esp_matter::command::create(cluster, id, COMMAND_FLAG_ACCEPTED,
                                        mediaPlaybackCommandCallback) == nullptr) {
            ESP_LOGW(TAG, "MEDIA_CMD_CREATE_FAILED id=0x%04X", static_cast<unsigned>(id));
        }
    }
    // Ответ PlaybackResponse должен присутствовать в списке команд кластера.
    if (esp_matter::command::create(cluster, MediaPlayback::Commands::PlaybackResponse::Id,
                                    COMMAND_FLAG_GENERATED, nullptr) == nullptr) {
        ESP_LOGW(TAG, "MEDIA_RESPONSE_CREATE_FAILED");
    }
}

// ---- Action endpoints: выбор режима и PC_ACTION ---------------------------
static esp_err_t setActionOnOff(size_t index, bool on)
{
    esp_matter_attr_val_t val = esp_matter_bool(on);
    const esp_err_t err = attribute::update(gActionEndpointId[index], OnOff::Id,
                                            OnOff::Attributes::OnOff::Id, &val);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "ACTION_STATE_UPDATE_FAILED action=%s on=%d err=%d",
                 kActionEndpoints[index].action, on ? 1 : 0, static_cast<int>(err));
    }
    return err;
}

// Таймер возврата ON, если пришла команда выключить активный переключатель.
// Штатный обработчик Off/Toggle успевает погасить OnOff, после чего мы снова
// включаем выбранный эндпоинт. gSelectedAction проверяем под тем же стек-локом,
// что и selectAction(): если за это время выбор сменился, старый эндпоинт не трогаем.
static void actionSnapBackTimerCallback(void *arg)
{
    const size_t index = static_cast<size_t>(reinterpret_cast<uintptr_t>(arg));
    if (index >= kActionEndpointCount) {
        return;
    }
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    if (gSelectedAction != static_cast<int>(index)) {
        ESP_LOGI(TAG, "ACTION_KEEP_STALE %s", kActionEndpoints[index].action);
        return;
    }
    const esp_err_t err = setActionOnOff(index, true);
    ESP_LOGI(TAG, "ACTION_KEEP_DONE %s err=%d", kActionEndpoints[index].action, static_cast<int>(err));
    agentSendState();
}

static void startActionSnapBack(size_t index)
{
    esp_timer_handle_t timer = gActionSnapTimer[index];
    if (timer == nullptr) {
        ESP_LOGE(TAG, "ACTION_KEEP_TIMER_MISSING %s", kActionEndpoints[index].action);
        return;
    }
    // Перезапуск: если таймер уже взведён, start_once вернул бы ESP_ERR_INVALID_STATE.
    (void)esp_timer_stop(timer);
    const esp_err_t err = esp_timer_start_once(timer, kActionSnapBackDelayUs);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "ACTION_KEEP_TIMER_START_FAILED %s err=%d", kActionEndpoints[index].action,
                 static_cast<int>(err));
    }
}

// Отложенный выбор для Toggle на НЕактивном эндпоинте. Штатный Toggle после
// нашего callback инвертирует OnOff (false -> true); если бы selectAction()
// вызывался до него, Toggle увидел бы уже true и выключил его — все три OFF.
// Поэтому через ~25 мс (штатный обработчик уже отработал) доводим выбор:
// выбранный ON, остальные OFF, CurrentMode, ACTION_SELECT.
static void actionDeferredSelectTimerCallback(void *arg)
{
    const size_t index = static_cast<size_t>(reinterpret_cast<uintptr_t>(arg));
    if (index >= kActionEndpointCount) {
        return;
    }
    (void)selectAction(static_cast<int>(index), "cmd");
}

static void startActionDeferredSelect(size_t index)
{
    esp_timer_handle_t timer = gActionSelectTimer[index];
    if (timer == nullptr) {
        ESP_LOGE(TAG, "ACTION_SELECT_TIMER_MISSING %s", kActionEndpoints[index].action);
        return;
    }
    (void)esp_timer_stop(timer);
    const esp_err_t err = esp_timer_start_once(timer, kActionDeferredSelectDelayUs);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "ACTION_SELECT_TIMER_START_FAILED %s err=%d", kActionEndpoints[index].action,
                 static_cast<int>(err));
    }
}

// Единая функция выбора режима: "cmd" (On/Toggle на ep4–6), "modeselect"
// (ChangeToMode ep3), "boot" (восстановление из ModeSelect.CurrentMode).
// Инвариант: ровно один action-эндпоинт ON. Сначала включаем выбранный, затем
// выключаем остальные (никогда не остаёмся со всеми OFF). CurrentMode
// (NONVOLATILE) обновляется здесь же — по нему идёт boot-восстановление.
// PC_ACTION НЕ печатается: действие выполняет только main Off (endpoint 1).
static esp_err_t selectAction(int index, const char *source)
{
    if (index < 0 || static_cast<size_t>(index) >= kActionEndpointCount) {
        return ESP_ERR_INVALID_ARG;
    }
    esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
    const bool already = (gSelectedAction == index);
    gSelectedAction = index;
    // Выбор сделан/подтверждён: снимаем отложенные таймеры (snap-back и
    // отложенный Toggle-выбор), чтобы старые отложенные действия не перебили его.
    for (size_t i = 0; i < kActionEndpointCount; ++i) {
        if (gActionSnapTimer[i] != nullptr) {
            (void)esp_timer_stop(gActionSnapTimer[i]);
        }
        if (gActionSelectTimer[i] != nullptr) {
            (void)esp_timer_stop(gActionSelectTimer[i]);
        }
    }
    esp_err_t firstErr = ESP_OK;
    esp_err_t err = setActionOnOff(static_cast<size_t>(index), true);
    if (err != ESP_OK) {
        firstErr = err;
    }
    for (size_t i = 0; i < kActionEndpointCount; ++i) {
        if (i == static_cast<size_t>(index)) {
            continue;
        }
        err = setActionOnOff(i, false);
        if (err != ESP_OK && firstErr == ESP_OK) {
            firstErr = err;
        }
    }
    if (gModeSelectEndpointId != 0) {
        esp_matter_attr_val_t val = esp_matter_uint8(static_cast<uint8_t>(index));
        err = attribute::update(gModeSelectEndpointId, ModeSelect::Id,
                                ModeSelect::Attributes::CurrentMode::Id, &val);
        if (err != ESP_OK) {
            ESP_LOGE(TAG, "ACTION_CURRENTMODE_UPDATE_FAILED mode=%d err=%d", index, static_cast<int>(err));
            if (firstErr == ESP_OK) {
                firstErr = err;
            }
        }
    }
    ESP_LOGI(TAG, "ACTION_SELECT %s source=%s already=%d", kActionEndpoints[index].action, source,
             already ? 1 : 0);
    agentSendState();
    return firstErr;
}

// Пользовательский callback команд On/Off/Toggle вызывается до штатной
// обработки и срабатывает при каждой команде, даже если атрибут уже равен
// целевому значению (сам атрибут в этом случае не меняется и PRE_UPDATE не
// приходит). ep1 — ALICE_CMD + state machine (On: optimistic ON/pending/wake;
// Off: MAIN_OFF/отмена); ep4–6 — выбор режима (ACTION_SELECT/ACTION_OFF ignored/
// ACTION_KEEP), без ALICE_CMD. ep2 (Volume) удалён.
static esp_err_t onOffCommandUserCallback(const chip::app::ConcreteCommandPath &commandPath,
                                          chip::TLV::TLVReader &tlvData, void *opaquePtr)
{
    (void)tlvData;
    (void)opaquePtr;
    const char *name = "UNKNOWN";
    switch (commandPath.mCommandId) {
    case OnOff::Commands::On::Id:
        name = "ON";
        break;
    case OnOff::Commands::Off::Id:
        name = "OFF";
        break;
    case OnOff::Commands::Toggle::Id:
        name = "TOGGLE";
        break;
    default:
        break;
    }

    const int action = actionIndexForEndpoint(commandPath.mEndpointId);
    if (action >= 0) {
        const size_t index = static_cast<size_t>(action);
        const char *actionName = kActionEndpoints[index].action;
        if (commandPath.mCommandId == OnOff::Commands::On::Id) {
            // On выбирает режим; повторный On на активном идемпотентен.
            (void)selectAction(action, "cmd");
        } else if (commandPath.mCommandId == OnOff::Commands::Toggle::Id) {
            if (gSelectedAction == action) {
                // Toggle активного -> остаётся ON (snap back), выбор не меняется.
                ESP_LOGI(TAG, "ACTION_OFF ignored %s", actionName);
                ESP_LOGI(TAG, "ACTION_KEEP %s", actionName);
                startActionSnapBack(index);
            } else {
                // Toggle выключенного -> выбрать его. Нельзя вызывать selectAction
                // до штатного Toggle: он поставил бы OnOff=true, а штатный Toggle
                // инвертировал бы в false (все три OFF). Откладываем выбор на ~25 мс,
                // после штатного обработчика (он включит эндпоинт false -> true).
                startActionDeferredSelect(index);
            }
        } else if (commandPath.mCommandId == OnOff::Commands::Off::Id) {
            if (gSelectedAction == action) {
                // Активный выключать нельзя: штатный Off погасит OnOff, таймер вернёт ON.
                ESP_LOGI(TAG, "ACTION_OFF ignored %s", actionName);
                ESP_LOGI(TAG, "ACTION_KEEP %s", actionName);
                startActionSnapBack(index);
            } else {
                // Неактивный и так Off — ничего не меняем.
                ESP_LOGI(TAG, "ACTION_OFF ignored %s", actionName);
            }
        }
        return ESP_OK;
    }

    ESP_LOGI(TAG, "ALICE_CMD %s", name);
    // 0.7.7: команда из приложения — в журнал (в т.ч. повторный On,
    // который при gPcOn=true штатно игнорируется; ALICE_CMD фиксируется до этого).
    if (commandPath.mEndpointId == gTvEndpointId) {
        journalAdd(kJEvAliceCmd, "cmd=%s", name);
    }
    // Основное устройство (endpoint 1): решение принимается по состоянию ДО
    // команды (gPcOn, его обновит PRE_UPDATE штатного обработчика).
    //   On / Toggle-из-Off: pending + lastOn + WOL/HID (agentHandleControllerOn);
    //   Off / Toggle-из-On: MAIN_OFF выбранной лампы или отмена pending
    //   (agentHandleControllerOff). При pc=0 повторная Off ничего не шлёт.
    // PC_ACTION больше не печатается: агент получает @A|EV|MAIN_OFF|sel=<ep>.
    // Локальный отчёт ПК (STATE ON/OFF) идёт через attribute::update, а не
    // через команду, поэтому сюда не попадает.
    if (commandPath.mEndpointId == gTvEndpointId) {
        if (commandPath.mCommandId == OnOff::Commands::On::Id) {
            agentHandleControllerOn();
        } else if (commandPath.mCommandId == OnOff::Commands::Off::Id) {
            agentHandleControllerOff();
        } else if (commandPath.mCommandId == OnOff::Commands::Toggle::Id) {
            if (gPcOn) {
                agentHandleControllerOff();
            } else {
                agentHandleControllerOn();
            }
        }
    }
    return ESP_OK;
}

// BasicInformation в Matter 1.5.1 читает NodeLabel не из esp-matter-атрибута,
// а из AttributePersistence. Заранее создаём KVS-провайдер и сохраняем строку;
// esp_matter при старте увидит уже заданный провайдер и не подменит его.
static void setupNodeLabelPersistence()
{
    CHIP_ERROR err = gAttributeStorageDelegate.Init(&chip::DeviceLayer::PersistedStorage::KeyValueStoreMgr());
    if (err != CHIP_NO_ERROR) {
        ESP_LOGE(TAG, "NODELABEL_KVS_INIT_FAILED %s", err.AsString());
        return;
    }
    err = gAttributePersistenceProvider.Init(&gAttributeStorageDelegate);
    if (err != CHIP_NO_ERROR) {
        ESP_LOGE(TAG, "NODELABEL_PROVIDER_INIT_FAILED %s", err.AsString());
        return;
    }
    chip::app::SetAttributePersistenceProvider(&gAttributePersistenceProvider);

    chip::app::Storage::String<32> desired;
    if (!desired.SetContent(chip::CharSpan(kNodeLabel, strlen(kNodeLabel)))) {
        ESP_LOGE(TAG, "NODELABEL_SET_FAILED");
        return;
    }
    chip::app::Storage::String<32> current;
    const chip::app::ConcreteAttributePath path(0, BasicInformation::Id,
                                               BasicInformation::Attributes::NodeLabel::Id);
    chip::app::AttributePersistence persistence(gAttributePersistenceProvider);
    const bool stored = persistence.LoadString(path, current);
    if (stored && current.Content().data_equal(desired.Content())) {
        ESP_LOGI(TAG, "NODELABEL_PERSISTED unchanged");
        return;
    }
    err = persistence.StoreString(path, desired);
    if (err == CHIP_NO_ERROR) {
        ESP_LOGI(TAG, "NODELABEL_PERSISTED ok");
    } else {
        ESP_LOGE(TAG, "NODELABEL_PERSIST_FAILED %s", err.AsString());
    }
}

// Необязательные атрибуты BasicInformation из провайдера должны быть объявлены
// в esp-matter до start(): иначе SerialNumber и другие не попадут в AttributeList
// и контроллер их не увидит (именно отсутствие SerialNumber ломало сопряжение
// с Яндексом в Arduino-версии).
static void setupBasicInformationExtras()
{
    cluster_t *basic = cluster::get(static_cast<uint16_t>(0), BasicInformation::Id);
    if (basic == nullptr) {
        ESP_LOGE(TAG, "BASIC_EXTRAS_NO_CLUSTER");
        return;
    }
    attribute_t *serial = cluster::basic_information::attribute::create_serial_number(
        basic, gSerialNumber, static_cast<uint16_t>(strlen(gSerialNumber)));
    attribute_t *mfg_date = cluster::basic_information::attribute::create_manufacturing_date(
        basic, gManufacturingDate, static_cast<uint16_t>(strlen(gManufacturingDate)));
    attribute_t *part_number = cluster::basic_information::attribute::create_part_number(
        basic, gPartNumber, static_cast<uint16_t>(strlen(gPartNumber)));
    attribute_t *label = cluster::basic_information::attribute::create_product_label(
        basic, gProductLabelText, static_cast<uint16_t>(strlen(gProductLabelText)));
    // Reachable=true: устройство доступно, пока ESP32 на связи. Помогает
    // контроллерам, которые читают этот необязательный атрибут для статуса
    // доступности; собственно онлайн/офлайн Matter-контроллер определяет по
    // успешности обмена и подписки. Пока ESP32 запитан, статус «на связи»
    // не зависит от того, спит ли ПК.
    attribute_t *reachable = cluster::basic_information::attribute::create_reachable(basic, true);
    ESP_LOGI(TAG, "BASIC_EXTRAS serial=%d mfg=%d part=%d label=%d reachable=%d",
             serial != nullptr, mfg_date != nullptr, part_number != nullptr,
             label != nullptr, reachable != nullptr);
}

// Необязательные атрибуты диагностики, которые Яндекс читает при сопряжении.
// GeneralDiagnostics: TotalOperationalHours и BootReason — значения отдаёт
// штатный ESP32-провайдер (часы работы в NVS, причина последней загрузки);
// ActiveHardwareFaults/ActiveRadioFaults/ActiveNetworkFaults — пустые списки
// (неисправностей нет), их отсутствие приводило к 4 отклонённым подпискам
// Яндекса на 0x33/0x05..0x07. Также регистрируем события GeneralDiagnostics и
// WiFiNetworkDiagnostics: Яндекс подписывается на них (0x33 events 0..3,
// 0x36 events 0..2), а Wi-Fi-делегат уже эмитит их через платформу.
// WiFiNetworkDiagnostics: включаем фичи PacketCounts/ErrorCounts, чтобы в
// AttributeList появились счётчики; часть из них ESP-IDF не измеряет, поэтому
// они будут читаться как null, без ошибки "Fail to retrieve data".
static void setupDiagnostics()
{
    cluster_t *general = cluster::get(static_cast<uint16_t>(0), GeneralDiagnostics::Id);
    attribute_t *total_hours = nullptr;
    attribute_t *boot_reason = nullptr;
    attribute_t *hw_faults = nullptr;
    attribute_t *radio_faults = nullptr;
    attribute_t *net_faults = nullptr;
    event_t *ev_hw = nullptr;
    event_t *ev_radio = nullptr;
    event_t *ev_net = nullptr;
    if (general != nullptr) {
        total_hours = cluster::general_diagnostics::attribute::create_total_operational_hours(general, 0);
        boot_reason = cluster::general_diagnostics::attribute::create_boot_reason(general, 0);
        hw_faults = cluster::general_diagnostics::attribute::create_active_hardware_faults(
            general, nullptr, 0, 0);
        radio_faults = cluster::general_diagnostics::attribute::create_active_radio_faults(
            general, nullptr, 0, 0);
        net_faults = cluster::general_diagnostics::attribute::create_active_network_faults(
            general, nullptr, 0, 0);
        // BootReason уже создаётся в cluster::general_diagnostics::create().
        ev_hw = cluster::general_diagnostics::event::create_hardware_fault_change(general);
        ev_radio = cluster::general_diagnostics::event::create_radio_fault_change(general);
        ev_net = cluster::general_diagnostics::event::create_network_fault_change(general);
    } else {
        ESP_LOGE(TAG, "DIAG_SETUP_NO_GENERAL_DIAGNOSTICS");
    }

    cluster_t *wifi = cluster::get(static_cast<uint16_t>(0), WiFiNetworkDiagnostics::Id);
    esp_err_t packet_err = ESP_FAIL;
    esp_err_t error_err = ESP_FAIL;
    attribute_t *max_rate = nullptr;
    event_t *ev_disc = nullptr;
    event_t *ev_assoc = nullptr;
    event_t *ev_conn = nullptr;
    if (wifi != nullptr) {
        packet_err = cluster::wifi_network_diagnostics::feature::packet_counts::add(wifi);
        error_err = cluster::wifi_network_diagnostics::feature::error_counts::add(wifi);
        // None of the optional WiFi attrs is enabled by default; CurrentMaxRate
        // is not feature-gated, so add it explicitly as null.
        max_rate = cluster::wifi_network_diagnostics::attribute::create_current_max_rate(
            wifi, nullable<uint64_t>());
        ev_disc = cluster::wifi_network_diagnostics::event::create_disconnection(wifi);
        ev_assoc = cluster::wifi_network_diagnostics::event::create_association_failure(wifi);
        ev_conn = cluster::wifi_network_diagnostics::event::create_connection_status(wifi);
    } else {
        ESP_LOGE(TAG, "DIAG_SETUP_NO_WIFI_DIAGNOSTICS");
    }

    ESP_LOGI(TAG,
             "DIAG_SETUP general=%d total_hours=%d boot_reason=%d wifi=%d packet_counts=%s "
             "error_counts=%s max_rate=%d faults=%d/%d/%d events=%d/%d/%d/%d/%d/%d",
             general != nullptr, total_hours != nullptr, boot_reason != nullptr,
             wifi != nullptr, esp_err_to_name(packet_err), esp_err_to_name(error_err),
             max_rate != nullptr,
             hw_faults != nullptr, radio_faults != nullptr, net_faults != nullptr,
             ev_hw != nullptr, ev_radio != nullptr, ev_net != nullptr,
             ev_disc != nullptr, ev_assoc != nullptr, ev_conn != nullptr);
}

// Ревизии по умолчанию для известных типов (из connectedhomeip/zzz_generated/
// app-common/devices/Ids.h). Точную ревизию можно передать вторым параметром
// команды TYPE: "TYPE 0x0028 2".
static uint8_t defaultDeviceTypeRevision(uint32_t id)
{
    switch (id) {
    case 0x0023: // Casting Video Player
        return 2;
    case 0x0028: // Basic Video Player
        return 2;
    case 0x0022: // Speaker
        return 1;
    case 0x0024: // Content App
        return 2;
    case 0x0029: // Casting Video Client
        return 2;
    case 0x002A: // Video Remote Control
        return 2;
    case 0x000F: // Generic Switch
        return 3;
    case 0x0100: // On/Off Light
        return 3;
    case 0x0103: // On/Off Light Switch
        return 3;
    case 0x010A: // On/Off Plug-in Unit
        return 3;
    case 0x0101: // Dimmable Light
        return 3;
    case 0x010B: // Dimmable Plug-In Unit
        return 4;
    case 0x0301: // Thermostat
        return 4;
    case 0x0302: // Temperature Sensor
        return 3;
    case 0x0107: // Occupancy Sensor
        return 4;
    case 0x0307: // Humidity Sensor
        return 2;
    case 0x0202: // Window Covering
        return 4;
    default:
        return 1;
    }
}

static void loadDeviceTypeSelection()
{
    if (gRtcDeviceTypeMagic == kDeviceTypeTestMagic && gRtcDeviceTypeId != 0 &&
        gRtcDeviceTypeVersion >= 1 && gRtcDeviceTypeVersion <= 255) {
        gDeviceTypeId = gRtcDeviceTypeId;
        gDeviceTypeVersion = static_cast<uint8_t>(gRtcDeviceTypeVersion);
        ESP_LOGI(TAG, "DEVICE_TYPE_SELECTED id=0x%04X rev=%u source=rtc",
                 static_cast<unsigned>(gDeviceTypeId), gDeviceTypeVersion);
        return;
    }
    gDeviceTypeId = kDefaultDeviceTypeId;
    gDeviceTypeVersion = kDefaultDeviceTypeVersion;
    gRtcDeviceTypeMagic = kDeviceTypeTestMagic;
    gRtcDeviceTypeId = gDeviceTypeId;
    gRtcDeviceTypeVersion = gDeviceTypeVersion;
    ESP_LOGI(TAG, "DEVICE_TYPE_SELECTED id=0x%04X rev=%u source=default",
             static_cast<unsigned>(gDeviceTypeId), gDeviceTypeVersion);
}

// Эндпоинт 1 — основное устройство. Тип берётся из RTC/TYPE; для текущего
// эксперимента это Casting Video Player 0x0023 rev2 (Descriptor, Identify,
// Groups, OnOff + KeypadInput, MediaPlayback, ContentLauncher). Медиа-кластеры
// добавляются только для медиа-типов (0x0023/0x0028); для остальных типов
// набор ограничивается Descriptor/Identify/Groups/OnOff.
static esp_err_t createMainEndpoint(node_t *node)
{
    endpoint_t *ep = endpoint::create(node, ENDPOINT_FLAG_NONE, nullptr);
    if (ep == nullptr) {
        ESP_LOGE(TAG, "MAIN_ENDPOINT_ERROR create_failed");
        return ESP_FAIL;
    }
    gTvEndpointId = endpoint::get_id(ep);

    if (endpoint::add_device_type(ep, gDeviceTypeId, gDeviceTypeVersion) != ESP_OK) {
        ESP_LOGE(TAG, "MAIN_ENDPOINT_ERROR device_type_failed");
        return ESP_FAIL;
    }

    cluster::descriptor::config_t descriptor_config;
    cluster::descriptor::create(ep, &descriptor_config, CLUSTER_FLAG_SERVER);

    cluster::identify::config_t identify_config;
    cluster_t *identify = cluster::identify::create(ep, &identify_config, CLUSTER_FLAG_SERVER);
    if (identify != nullptr) {
        // Штатные обёртки устройств добавляют optional-команду TriggerEffect.
        cluster::identify::command::create_trigger_effect(identify);
    }

    cluster::groups::config_t groups_config;
    cluster::groups::create(ep, &groups_config, CLUSTER_FLAG_SERVER);

    cluster::on_off::config_t on_off_config;
    on_off_config.on_off = false;
    cluster_t *on_off = cluster::on_off::create(ep, &on_off_config, CLUSTER_FLAG_SERVER);
    if (on_off == nullptr) {
        ESP_LOGE(TAG, "MAIN_ENDPOINT_ERROR onoff_failed");
        return ESP_FAIL;
    }
    // Низкоуровневый on_off::create() добавляет только команду Off; On и Toggle
    // добавляют высокоуровневые обёртки устройств. Делаем это явно, иначе
    // приложение получало бы UnsupportedCommand на «включить».
    if (cluster::on_off::command::create_on(on_off) == nullptr ||
        cluster::on_off::command::create_toggle(on_off) == nullptr) {
        ESP_LOGE(TAG, "MAIN_ENDPOINT_ERROR onoff_commands_failed");
        return ESP_FAIL;
    }
    for (uint32_t id : {OnOff::Commands::On::Id, OnOff::Commands::Off::Id,
                        OnOff::Commands::Toggle::Id}) {
        command_t *cmd = esp_matter::command::get(on_off, id, COMMAND_FLAG_ACCEPTED);
        if (cmd != nullptr) {
            esp_matter::command::set_user_callback(cmd, onOffCommandUserCallback);
        } else {
            ESP_LOGW(TAG, "ONOFF_CMD_MISSING id=0x%02X", static_cast<unsigned>(id));
        }
    }

    cluster_t *keypad = nullptr;
    cluster_t *media = nullptr;
    cluster_t *content = nullptr;
    const bool is_media = (gDeviceTypeId == 0x0023 || gDeviceTypeId == 0x0028);
    if (is_media) {
        // KeypadInput: штатный серверный кластер esp-matter со своим делегатом.
        cluster::keypad_input::config_t keypad_config;
        keypad_config.delegate = &gKeypadInputDelegate;
        keypad = cluster::keypad_input::create(ep, &keypad_config, CLUSTER_FLAG_SERVER);

        // MediaPlayback: высокоуровневой обёртки в esp-matter 1.5.1 нет.
        media = cluster::create(ep, static_cast<uint32_t>(MediaPlayback::Id), CLUSTER_FLAG_SERVER);
        if (media != nullptr) {
            attribute::create(media, MediaPlayback::Attributes::CurrentState::Id, ATTRIBUTE_FLAG_NONE,
                              esp_matter_enum8(gPlaybackState));
            cluster::global::attribute::create_feature_map(media, 0);
            cluster::global::attribute::create_cluster_revision(media, 2);
            createMediaPlaybackCommands(media);
        }

        // ContentLauncher: минимальный вариант (FeatureMap=0).
        content = cluster::create(ep, static_cast<uint32_t>(ContentLauncher::Id), CLUSTER_FLAG_SERVER);
        if (content != nullptr) {
            cluster::global::attribute::create_feature_map(content, 0);
            cluster::global::attribute::create_cluster_revision(content, 1);
        }
    }

    ESP_LOGI(TAG, "MAIN_ENDPOINT id=%u type=0x%04X ver=%u onoff=1 media_type=%d keypad=%d media=%d content=%d",
             gTvEndpointId, static_cast<unsigned>(gDeviceTypeId), gDeviceTypeVersion,
             is_media ? 1 : 0, keypad != nullptr ? 1 : 0, media != nullptr ? 1 : 0,
             content != nullptr ? 1 : 0);
    if (is_media && (keypad == nullptr || media == nullptr || content == nullptr)) {
        return ESP_FAIL;
    }
    return ESP_OK;
}


// ---- Mode Select (endpoint 3) -------------------------------------------
// Device type 0x0027 rev1: три именованных действия ПК. CONFIG_SUPPORT_MODE_SELECT_CLUSTER
// выключен (Kconfig не меняем), поэтому ZCL-сервер ModeSelect не собран — создаём raw-кластер
// 0x0050. SupportedModes — list[ModeOptionStruct]; esp-matter 1.5.1 не умеет кодировать
// ESP_MATTER_VAL_TYPE_ARRAY через attribute_data_encode_buffer, поэтому атрибут создаётся
// MANAGED_INTERNALLY (как в штатной обёртке), а значение отдаёт AAI ниже. Остальные атрибуты
// AAI пропускает (CHIP_NO_ERROR без Encode) — их читает штатный путь esp-matter.

class AliceModeSelectAai final : public chip::app::AttributeAccessInterface
{
public:
    AliceModeSelectAai()
        : chip::app::AttributeAccessInterface(chip::Optional<chip::EndpointId>::Missing(),
                                              ModeSelect::Id)
    {
    }

    CHIP_ERROR Read(const chip::app::ConcreteReadAttributePath &path,
                    chip::app::AttributeValueEncoder &encoder) override
    {
        if (path.mClusterId != ModeSelect::Id ||
            path.mAttributeId != ModeSelect::Attributes::SupportedModes::Id) {
            return CHIP_NO_ERROR;
        }
        return encoder.EncodeList([](const auto &listEncoder) -> CHIP_ERROR {
            for (size_t i = 0; i < kModeSelectModeCount; ++i) {
                ModeSelect::Structs::ModeOptionStruct::Type option;
                option.label = chip::CharSpan(kModeSelectModes[i].label,
                                              strlen(kModeSelectModes[i].label));
                option.mode = kModeSelectModes[i].mode;
                // SemanticTags — conformance M (поле всегда на проводе); пустой список
                // означает «анонимный режим»; StandardNamespace при этом null.
                option.semanticTags = chip::app::DataModel::List<
                    const ModeSelect::Structs::SemanticTagStruct::Type>();
                ReturnErrorOnFailure(listEncoder.Encode(option));
            }
            return CHIP_NO_ERROR;
        });
    }
};
static AliceModeSelectAai gModeSelectAai;

// ChangeToMode (ID 0x00): NewMode uint8. В esp-matter 1.5.1 ответ status-only
// (ChangeToModeResponse отсутствует, kGeneratedCommandsCount=0), поэтому статус
// отправляем сами через CommandHandler::AddStatus; CommandResponseHelper не нужен.
static esp_err_t modeSelectChangeToModeCallback(const chip::app::ConcreteCommandPath &commandPath,
                                                chip::TLV::TLVReader &tlvData, void *opaquePtr)
{
    using chip::Protocols::InteractionModel::Status;
    auto *handler = static_cast<chip::app::CommandHandler *>(opaquePtr);
    if (handler == nullptr) {
        ESP_LOGE(TAG, "MODE_SELECT_CMD no_handler");
        return ESP_ERR_INVALID_ARG;
    }

    ModeSelect::Commands::ChangeToMode::DecodableType request;
    const CHIP_ERROR decodeErr = request.Decode(tlvData);
    if (decodeErr != CHIP_NO_ERROR) {
        ESP_LOGE(TAG, "MODE_SELECT_DECODE_FAILED err=%s", decodeErr.AsString());
        handler->AddStatus(commandPath, Status::InvalidCommand);
        return ESP_OK;
    }

    const uint8_t newMode = request.newMode;
    if (newMode >= kModeSelectModeCount) {
        ESP_LOGW(TAG, "MODE_SELECT_CMD rejected mode=%u", static_cast<unsigned>(newMode));
        handler->AddStatus(commandPath, Status::InvalidCommand);
        return ESP_OK;
    }

    // Тот же выбор, что и у радиогруппы ep4–6: selectAction обновляет
    // gSelectedAction, OnOff ep4–6, ModeSelect.CurrentMode (NONVOLATILE, для
    // boot-восстановления) и печатает ACTION_SELECT. PC_ACTION здесь НЕ печатаем:
    // действие выполняется при выключении основного устройства (endpoint 1).
    const esp_err_t err = selectAction(static_cast<int>(newMode), "modeselect");
    ESP_LOGI(TAG, "MODE_SELECT_CMD mode=%u name=%s err=%d", static_cast<unsigned>(newMode),
             kModeSelectModes[newMode].action, static_cast<int>(err));
    if (err != ESP_OK) {
        handler->AddStatus(commandPath, Status::Failure);
        return ESP_OK;
    }
    handler->AddStatus(commandPath, Status::Success);
    return ESP_OK;
}

static esp_err_t createModeSelectEndpoint(node_t *node)
{
    endpoint_t *ep = endpoint::create(node, ENDPOINT_FLAG_NONE, nullptr);
    if (ep == nullptr) {
        ESP_LOGE(TAG, "MODE_SELECT_ENDPOINT_ERROR create_failed");
        return ESP_FAIL;
    }
    gModeSelectEndpointId = endpoint::get_id(ep);

    if (endpoint::add_device_type(ep, 0x0027, 1) != ESP_OK) {
        ESP_LOGE(TAG, "MODE_SELECT_ENDPOINT_ERROR device_type_failed");
        return ESP_FAIL;
    }

    // Descriptor: без него контроллер не увидит состав endpoint (DeviceTypeList/ServerList).
    // Identify/Groups для device type 0x0027 не обязательны — не создаём.
    cluster::descriptor::config_t descriptor_config;
    cluster_t *descriptor = cluster::descriptor::create(ep, &descriptor_config, CLUSTER_FLAG_SERVER);
    if (descriptor == nullptr) {
        ESP_LOGE(TAG, "MODE_SELECT_ENDPOINT_ERROR descriptor_failed");
        return ESP_FAIL;
    }

    // Raw-кластер 0x0050. Не вызывать cluster::mode_select::create(): при выключенном
    // CONFIG_SUPPORT_MODE_SELECT_CLUSTER его ZCL-колбэки не собраны (undefined reference).
    cluster_t *ms = cluster::create(ep, static_cast<uint32_t>(ModeSelect::Id), CLUSTER_FLAG_SERVER);
    if (ms == nullptr) {
        ESP_LOGE(TAG, "MODE_SELECT_ENDPOINT_ERROR cluster_failed");
        return ESP_FAIL;
    }

    static constexpr uint16_t kDescriptionMaxLength = 64;
    attribute_t *desc = attribute::create(
        ms, ModeSelect::Attributes::Description::Id, ATTRIBUTE_FLAG_NONE,
        esp_matter_char_str(kModeSelectDescription, static_cast<uint16_t>(strlen(kModeSelectDescription))),
        kDescriptionMaxLength);
    attribute_t *ns = attribute::create(
        ms, ModeSelect::Attributes::StandardNamespace::Id, ATTRIBUTE_FLAG_NULLABLE,
        esp_matter_nullable_enum16(nullable<uint16_t>()));
    // SupportedModes: MANAGED_INTERNALLY (значение не хранится в esp-matter) + AAI.
    attribute_t *supported = attribute::create(
        ms, ModeSelect::Attributes::SupportedModes::Id, ATTRIBUTE_FLAG_MANAGED_INTERNALLY,
        esp_matter_array(nullptr, 0, 0));
    // CurrentMode: uint8, NONVOLATILE, начальное значение 0.
    attribute_t *current = attribute::create(
        ms, ModeSelect::Attributes::CurrentMode::Id, ATTRIBUTE_FLAG_NONVOLATILE,
        esp_matter_uint8(0));
    attribute_t *feature = cluster::global::attribute::create_feature_map(ms, 0);
    // Ревизия кластера Mode Select в Matter 1.5.1 — 2 (device type — rev 1).
    attribute_t *revision = cluster::global::attribute::create_cluster_revision(ms, 2);
    command_t *cmd = esp_matter::command::create(
        ms, ModeSelect::Commands::ChangeToMode::Id, COMMAND_FLAG_ACCEPTED,
        modeSelectChangeToModeCallback);
    // AAI регистрируем до esp_matter::start(); оно отдаёт только SupportedModes.
    const bool aai_ok = chip::app::AttributeAccessInterfaceRegistry::Instance().Register(&gModeSelectAai);

    const bool ok = desc != nullptr && ns != nullptr && supported != nullptr && current != nullptr &&
                    feature != nullptr && revision != nullptr && cmd != nullptr && aai_ok;
    ESP_LOGI(TAG,
             "MODE_SELECT_ENDPOINT id=%u type=0x0027 ver=1 desc=%d ns=%d supported=%d current=%d "
             "feature=%d revision=%d cmd=%d aai=%d",
             static_cast<unsigned>(gModeSelectEndpointId), desc != nullptr, ns != nullptr,
             supported != nullptr, current != nullptr, feature != nullptr, revision != nullptr,
             cmd != nullptr, aai_ok ? 1 : 0);
    if (!ok) {
        ESP_LOGE(TAG, "MODE_SELECT_ENDPOINT_ERROR setup_incomplete");
        return ESP_FAIL;
    }
    return ESP_OK;
}

// ---- Action endpoints ep4–ep6 (On/Off Light 0x0100 rev3) -------------------
// Кластеры как у основного устройства без медиа: Descriptor, Identify
// (+TriggerEffect), Groups, OnOff. Команды Off/On/Toggle обрабатываются
// onOffCommandUserCallback (выбор режима/PC_ACTION). Создаются строго после ep3,
// чтобы получить id 4, 5, 6.
static esp_err_t createActionEndpoint(node_t *node, size_t index)
{
    const char *action = kActionEndpoints[index].action;
    endpoint_t *ep = endpoint::create(node, ENDPOINT_FLAG_NONE, nullptr);
    if (ep == nullptr) {
        ESP_LOGE(TAG, "ACTION_ENDPOINT_ERROR create_failed action=%s", action);
        return ESP_FAIL;
    }
    const uint16_t endpoint_id = endpoint::get_id(ep);
    gActionEndpointId[index] = endpoint_id;

    if (endpoint::add_device_type(ep, kActionDeviceTypeId, kActionDeviceTypeVersion) != ESP_OK) {
        ESP_LOGE(TAG, "ACTION_ENDPOINT_ERROR device_type_failed action=%s", action);
        return ESP_FAIL;
    }

    cluster::descriptor::config_t descriptor_config;
    cluster::descriptor::create(ep, &descriptor_config, CLUSTER_FLAG_SERVER);

    cluster::identify::config_t identify_config;
    cluster_t *identify = cluster::identify::create(ep, &identify_config, CLUSTER_FLAG_SERVER);
    if (identify != nullptr) {
        // Штатные обёртки устройств добавляют optional-команду TriggerEffect.
        cluster::identify::command::create_trigger_effect(identify);
    }

    cluster::groups::config_t groups_config;
    cluster::groups::create(ep, &groups_config, CLUSTER_FLAG_SERVER);

    // По умолчанию выбран hibernate (ep4): его OnOff=true, остальные false.
    // Финальные состояния после старта синхронизируются с ModeSelect.CurrentMode
    // (restoreActionSelectionFromModeSelect), т.к. OnOff NONVOLATILE.
    cluster::on_off::config_t on_off_config;
    on_off_config.on_off = (index == 0);
    cluster_t *on_off = cluster::on_off::create(ep, &on_off_config, CLUSTER_FLAG_SERVER);
    if (on_off == nullptr) {
        ESP_LOGE(TAG, "ACTION_ENDPOINT_ERROR onoff_failed action=%s", action);
        return ESP_FAIL;
    }
    if (cluster::on_off::command::create_on(on_off) == nullptr ||
        cluster::on_off::command::create_toggle(on_off) == nullptr) {
        ESP_LOGE(TAG, "ACTION_ENDPOINT_ERROR onoff_commands_failed action=%s", action);
        return ESP_FAIL;
    }
    for (uint32_t id : {OnOff::Commands::On::Id, OnOff::Commands::Off::Id,
                        OnOff::Commands::Toggle::Id}) {
        command_t *cmd = esp_matter::command::get(on_off, id, COMMAND_FLAG_ACCEPTED);
        if (cmd != nullptr) {
            esp_matter::command::set_user_callback(cmd, onOffCommandUserCallback);
        } else {
            ESP_LOGW(TAG, "ACTION_ENDPOINT_ERROR cmd_missing id=0x%02X action=%s",
                     static_cast<unsigned>(id), action);
        }
    }

    // Один one-shot таймер на эндпоинт — для возврата ON, если пришла команда
    // выключить активный переключатель (snap back). Создаём заранее, до старта.
    if (gActionSnapTimer[index] == nullptr) {
        esp_timer_create_args_t timer_args = {};
        timer_args.callback = actionSnapBackTimerCallback;
        timer_args.arg = reinterpret_cast<void *>(static_cast<uintptr_t>(index));
        timer_args.dispatch_method = ESP_TIMER_TASK;
        timer_args.name = "action_keep";
        const esp_err_t timer_err = esp_timer_create(&timer_args, &gActionSnapTimer[index]);
        if (timer_err != ESP_OK) {
            ESP_LOGE(TAG, "ACTION_ENDPOINT_ERROR timer_failed action=%s err=%d", action,
                     static_cast<int>(timer_err));
            return ESP_FAIL;
        }
    }
    if (gActionSelectTimer[index] == nullptr) {
        esp_timer_create_args_t timer_args = {};
        timer_args.callback = actionDeferredSelectTimerCallback;
        timer_args.arg = reinterpret_cast<void *>(static_cast<uintptr_t>(index));
        timer_args.dispatch_method = ESP_TIMER_TASK;
        timer_args.name = "action_sel";
        const esp_err_t timer_err = esp_timer_create(&timer_args, &gActionSelectTimer[index]);
        if (timer_err != ESP_OK) {
            ESP_LOGE(TAG, "ACTION_ENDPOINT_ERROR select_timer_failed action=%s err=%d", action,
                     static_cast<int>(timer_err));
            return ESP_FAIL;
        }
    }

    ESP_LOGI(TAG, "ACTION_ENDPOINT id=%u action=%s type=0x0100", static_cast<unsigned>(endpoint_id),
             action);
    return ESP_OK;
}

static esp_err_t createActionEndpoints(node_t *node)
{
    bool ok = true;
    for (size_t i = 0; i < kActionEndpointCount; ++i) {
        if (createActionEndpoint(node, i) != ESP_OK) {
            ok = false;
        }
    }
    return ok ? ESP_OK : ESP_FAIL;
}

// После старта привести gSelectedAction и OnOff ep4–6 в соответствие с
// ModeSelect.CurrentMode (NONVOLATILE): именно он — сохранённый выбор режима.
// При ошибке чтения/вне диапазона — hibernate (0).
static void restoreActionSelectionFromModeSelect()
{
    int mode = 0;
    if (gModeSelectEndpointId != 0) {
        esp_matter_attr_val_t val = esp_matter_invalid(nullptr);
        if (attribute::get_val(gModeSelectEndpointId, ModeSelect::Id,
                               ModeSelect::Attributes::CurrentMode::Id, &val) == ESP_OK &&
            val.val.u8 < kActionEndpointCount) {
            mode = static_cast<int>(val.val.u8);
        } else {
            ESP_LOGW(TAG, "ACTION_RESTORE fallback=0");
        }
    }
    (void)selectAction(mode, "boot");
    ESP_LOGI(TAG, "ACTION_RESTORE current_mode=%d selected=%s", mode, kActionEndpoints[mode].action);
}

static void app_event_cb(const ChipDeviceEvent *event, intptr_t arg)
{
    (void)arg;
    switch (event->Type) {
    case chip::DeviceLayer::DeviceEventType::kCommissioningComplete:
        ESP_LOGI(TAG, "MATTER_EVENT CommissioningComplete");
        led_status_set_link(LED_LINK_ONLINE);
        break;
    case chip::DeviceLayer::DeviceEventType::kOperationalNetworkEnabled:
        ESP_LOGI(TAG, "MATTER_EVENT OperationalNetworkEnabled");
        if (chip::Server::GetInstance().GetFabricTable().FabricCount() > 0) {
            led_status_set_link(LED_LINK_ONLINE);
        }
        break;
    case chip::DeviceLayer::DeviceEventType::kCommissioningWindowOpened:
        ESP_LOGI(TAG, "MATTER_EVENT CommissioningWindowOpened");
        // 0.6.0: момент открытия окна — для remaining в @A|PAIR|state/OPEN.
        gPairWindowOpenedMs = agentNowMs();
        led_status_set_link(LED_LINK_PAIRING);
        break;
    case chip::DeviceLayer::DeviceEventType::kCommissioningWindowClosed:
        ESP_LOGI(TAG, "MATTER_EVENT CommissioningWindowClosed");
        gPairWindowOpenedMs = 0;
        led_status_set_link(chip::Server::GetInstance().GetFabricTable().FabricCount() > 0
                                ? LED_LINK_ONLINE
                                : LED_LINK_PAIRING);
        break;
    case chip::DeviceLayer::DeviceEventType::kFabricCommitted:
        ESP_LOGI(TAG, "MATTER_EVENT FabricCommitted");
        led_status_set_link(LED_LINK_ONLINE);
        break;
    case chip::DeviceLayer::DeviceEventType::kFabricRemoved:
        ESP_LOGI(TAG, "MATTER_EVENT FabricRemoved");
        led_status_set_link(chip::Server::GetInstance().GetFabricTable().FabricCount() > 0
                                ? LED_LINK_ONLINE
                                : LED_LINK_PAIRING);
        break;
    case chip::DeviceLayer::DeviceEventType::kFabricUpdated:
        led_status_set_link(chip::Server::GetInstance().GetFabricTable().FabricCount() > 0
                                ? LED_LINK_ONLINE
                                : LED_LINK_PAIRING);
        break;
    default:
        break;
    }
}

// 0.4.1 (M3): стереть Wi‑Fi токен перед factory reset; при ошибке NVS — до 3 попыток.
// При неудаче BOOT/TYPE НЕ выполняют factory reset (иначе старый токен остался бы
// действительным у старого владельца) и громко логируют/отвечают ERR. alice_agent
// (WOL MAC/HID) не трогается; RAM-копия токена обнуляется в alice_net_erase_token всегда.
static esp_err_t agentEraseWifiTokenForReset(const char *what)
{
    esp_err_t err = ESP_FAIL;
    for (int attempt = 1; attempt <= 3; ++attempt) {
        err = alice_net_erase_token();
        if (err == ESP_OK) {
            return ESP_OK;
        }
        ESP_LOGE(TAG, "%s_TOKEN_ERASE_FAILED attempt=%d err=%d", what, attempt,
                 static_cast<int>(err));
        vTaskDelay(pdMS_TO_TICKS(100));
    }
    return err;
}

// ---- 0.6.0: @A|PAIR / @A|RESET, окно сопряжения, сбросы -----------

// Остаток окна сопряжения, сек (0 = закрыто). Вызывать под ScopedChipStackLock /
// в CHIP-потоке. Таймаут окон, открытых нами (@A|PAIR|OPEN) и авто-окна после
// сброса/первого включения, = kPairWindowTimeoutSec (900 = CONFIG_CHIP_DISCOVERY_TIMEOUT_SECS).
// Для окон, открытых внешним Matter-коммишнером с меньшим таймаутом, remaining —
// оценка сверху (≤900); авторитетен признак window. Если момент открытия не
// отслежен (событие не пришло) — возвращаем 900 (верхняя оценка).
static int pairWindowRemainingSecLocked()
{
    if (!chip::Server::GetInstance().GetCommissioningWindowManager().IsCommissioningWindowOpen()) {
        return 0;
    }
    const int64_t opened = gPairWindowOpenedMs;
    if (opened <= 0) {
        return static_cast<int>(kPairWindowTimeoutSec);
    }
    const int64_t elapsed = (agentNowMs() - opened) / 1000;
    int64_t rem = kPairWindowTimeoutSec - elapsed;
    if (rem < 0) {
        rem = 0;
    }
    if (rem > kPairWindowTimeoutSec) {
        rem = kPairWindowTimeoutSec;
    }
    return static_cast<int>(rem);
}

// NVS: стереть namespace целиком (nvs_erase_all + commit), до kResetNvsAttempts попыток.
// Ошибка → возврат ошибки (вызывающий делает RESET_ABORTED без сброса/ребута, M3-подход).
static esp_err_t agentNvsEraseNamespace(const char *ns, const char *what)
{
    esp_err_t err = ESP_FAIL;
    for (int attempt = 1; attempt <= kResetNvsAttempts; ++attempt) {
        nvs_handle_t h;
        err = nvs_open(ns, NVS_READWRITE, &h);
        if (err == ESP_OK) {
            err = nvs_erase_all(h);
            if (err == ESP_OK) {
                err = nvs_commit(h);
            }
            nvs_close(h);
        }
        if (err == ESP_OK) {
            ESP_LOGI(TAG, "%s_NVS_ERASED ns=%s attempt=%d", what, ns, attempt);
            return ESP_OK;
        }
        ESP_LOGE(TAG, "%s_NVS_ERASE_FAILED ns=%s attempt=%d err=%d", what, ns, attempt,
                 static_cast<int>(err));
        vTaskDelay(pdMS_TO_TICKS(100));
    }
    return err;
}

// Отложенный ребут после @A|RESET|ok. Вызывается из esp_timer (НЕ из USB/TCP-задачи):
// к этому моменту ok уже поставлен в очередь, а транспорт успел его отдать.
// esp_matter::factory_reset() повторно стирает esp_matter_kvs (уже стёрт нами) и
// планирует CHIP factory reset: DeleteAllFabrics → DoFactoryReset (chip-config/
// chip-counters, esp_wifi_restore, KVS EraseAll) → esp_restart (BOOT 5 с путь).
static void agentResetTimerCallback(void *arg)
{
    (void)arg;
    const int64_t delay_ms = agentNowMs() - gResetRequestedMs;
    ESP_LOGI(TAG, "RESET_REBOOT kind=%s delay_ms=%lld", gResetPendingKind,
             static_cast<long long>(delay_ms));
    const esp_err_t resetErr = esp_matter::factory_reset();
    ESP_LOGI(TAG, "RESET_FACTORY_RESET kind=%s err=%d", gResetPendingKind, static_cast<int>(resetErr));
    // Дальше штатный путь factory_reset: DoFactoryReset → esp_restart.
}

// ---- 0.7.3: OPEN/CLOSE окна сопряжения — в CHIP-потоке ----------------
// 0.7.2 и раньше OpenBasicCommissioningWindow/CloseCommissioningWindow вызывались
// прямо из USB/TCP-задачи (agentHandlePairCommand) под ScopedChipStackLock.
// На несопряжённом донгле @A|PAIR|CLOSE по USB стабильно перезагружал донгл (2×,
// 01:21; стек usb_link_task уже 8192 — глубины/контекста app-задачи не хватало).
// В CHIP-потоке эти вызовы — штатный контекст (там же их делает и таймаут окна
// 900 с: HandleCommissioningWindowTimeout → CloseCommissioningWindow). Выполняем
// их через PlatformMgr().ScheduleWork: CHIP-задача исполняет callback под своим
// стек-локом, поэтому внутри callback ScopedChipStackLock НЕ берём; вызывающий
// поток лок не держит и ждёт завершения на семафоре (≤ kPairWorkTimeoutMs).
enum { PAIR_OP_OPEN = 0, PAIR_OP_CLOSE = 1 };

typedef struct {
    int op;
    bool commissioned;   /* OPEN: fabrics>0 → ERR commissioned (0.7.2) */
    unsigned fabrics;
    int window_now;
    bool already;        /* OPEN: окно уже было открыто (не продлеваем) */
    int remaining;
    long open_err;       /* OPEN: CHIP_ERROR.AsInteger() */
    bool closed;         /* CLOSE: окно было открыто и закрыто */
} pair_window_work_t;

static pair_window_work_t gPairWork;
static bool gPairWorkBusy = false;   /* work-item отправлен в CHIP-поток, ещё не завершён */

static void pairWindowWorkCallback(intptr_t arg)
{
    pair_window_work_t *w = reinterpret_cast<pair_window_work_t *>(arg);
    auto &cwm = chip::Server::GetInstance().GetCommissioningWindowManager();
    if (w->op == PAIR_OP_OPEN) {
        w->fabrics = static_cast<unsigned>(
            chip::Server::GetInstance().GetFabricTable().FabricCount());
        w->window_now = cwm.IsCommissioningWindowOpen() ? 1 : 0;
        if (w->fabrics > 0) {
            // 0.7.2: BLE после коммиссионинга погашен (CONFIG_USE_BLE_ONLY_FOR_
            // COMMISSIONING: BLEMgr().Shutdown → kBleDeinitAndMemReleased) — окно на
            // сопряжённом не открываем; пересопряжение — RESET|PAIRING.
            w->commissioned = true;
        } else if (w->window_now) {
            w->already = true;   // идемпотентно: окно не переоткрываем/не продлеваем
            w->remaining = pairWindowRemainingSecLocked();
        } else {
            const CHIP_ERROR err = cwm.OpenBasicCommissioningWindow(
                chip::System::Clock::Seconds32(static_cast<uint32_t>(kPairWindowTimeoutSec)),
                chip::CommissioningWindowAdvertisement::kAllSupported);
            w->open_err = static_cast<long>(err.AsInteger());
            if (err == CHIP_NO_ERROR) {
                // Событие kCommissioningWindowOpened придёт асинхронно; фиксируем момент
                // сразу, чтобы remaining был точным уже в первом ответе.
                gPairWindowOpenedMs = agentNowMs();
                w->remaining = static_cast<int>(kPairWindowTimeoutSec);
            }
        }
    } else {
        w->window_now = cwm.IsCommissioningWindowOpen() ? 1 : 0;
        if (w->window_now) {
            cwm.CloseCommissioningWindow();
            w->closed = true;
        }
        gPairWindowOpenedMs = 0;
    }
    /* Разбудить вызывающий поток. После give w больше не трогаем. */
    (void)xSemaphoreGive(gPairWorkDone);
}

/* Выполнить OPEN/CLOSE в CHIP-потоке; true — CHIP-поток завершил за ≤ kPairWorkTimeoutMs.
 * Вызывающий НЕ держит ScopedChipStackLock (CHIP-задаче нужен лок, чтобы исполнить work). */
static bool pairWindowWorkRun(int op, pair_window_work_t *out)
{
    if (gPairWorkMutex == nullptr || gPairWorkDone == nullptr) {
        return false;
    }
    if (xSemaphoreTake(gPairWorkMutex, pdMS_TO_TICKS(500)) != pdTRUE) {
        return false;
    }
    /* Если предыдущий work-item «завис» (прошлый вызов вышел по таймауту) — дождаться его,
     * чтобы не перезаписать gPairWork до исполнения в CHIP-потоке. */
    if (gPairWorkBusy) {
        if (xSemaphoreTake(gPairWorkDone, pdMS_TO_TICKS(500)) != pdTRUE) {
            xSemaphoreGive(gPairWorkMutex);
            return false;
        }
        gPairWorkBusy = false;
    }
    memset(&gPairWork, 0, sizeof(gPairWork));
    gPairWork.op = op;
    gPairWorkBusy = true;
    bool ok = false;
    const CHIP_ERROR sched = chip::DeviceLayer::PlatformMgr().ScheduleWork(
        pairWindowWorkCallback, reinterpret_cast<intptr_t>(&gPairWork));
    if (sched == CHIP_NO_ERROR) {
        if (xSemaphoreTake(gPairWorkDone, pdMS_TO_TICKS(kPairWorkTimeoutMs)) == pdTRUE) {
            gPairWorkBusy = false;
            *out = gPairWork;
            ok = true;
        }
    } else {
        gPairWorkBusy = false;
    }
    xSemaphoreGive(gPairWorkMutex);
    return ok;
}

// @A|PAIR [|GET|OPEN|CLOSE] — статус/окно сопряжения (USB и AUTH-TCP).
// Ответы: state|commissioned=…|fabrics=…|window=…|remaining=…;
// ok|window=1|remaining=… (OPEN); ok|window=0|remaining=0 (CLOSE).
// Ошибки: ERR cmd=PAIR reason=bad_arg|not_ready|internal|commissioned.
// 0.7.2: OPEN на уже сопряжённом донгле (fabrics>0) → ERR commissioned:
// после коммиссионинга BLE штатно выключен (CONFIG_USE_BLE_ONLY_FOR_COMMISSIONING:
// BLEMgr().Shutdown() → kBleDeinitAndMemReleased, DriveBLEState больше не поднимает
// рекламу), поэтому окно на сопряжённом не открывается. Пересопряжение — RESET|PAIRING
// (ребут → fabrics=0 → авто-окно 15 мин с BLE-рекламой).
// 0.7.3: OPEN/CLOSE выполняются в CHIP-потоке через pairWindowWorkRun()
// (ScheduleWork + семафор, ≤ kPairWorkTimeoutMs) — не из USB/TCP-задачи; GET — как
// раньше (простое чтение под ScopedChipStackLock).
static void agentHandlePairCommand(char **fields, size_t fieldCount)
{
    const char *sub = (fieldCount >= 3) ? fields[2] : "GET";
    const bool isGet = (strcmp(sub, "GET") == 0);
    const bool isOpen = (strcmp(sub, "OPEN") == 0);
    const bool isClose = (strcmp(sub, "CLOSE") == 0);
    if (!isGet && !isOpen && !isClose) {
        agentSendErr("PAIR", "bad_arg");
        return;
    }
    if (!gMatterStarted) {
        ESP_LOGW(TAG, "PAIR not_ready sub=%s", sub);
        agentSendErr("PAIR", "not_ready");
        return;
    }
    char buf[96];
    if (isGet) {
        unsigned fabrics = 0;
        int window = 0;
        int remaining = 0;
        {
            esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
            fabrics = static_cast<unsigned>(
                chip::Server::GetInstance().GetFabricTable().FabricCount());
            window = chip::Server::GetInstance()
                             .GetCommissioningWindowManager()
                             .IsCommissioningWindowOpen()
                         ? 1
                         : 0;
            remaining = window ? pairWindowRemainingSecLocked() : 0;
        }
        const int commissioned = fabrics > 0 ? 1 : 0;
        ESP_LOGI(TAG, "PAIR_STATE commissioned=%d fabrics=%u window=%d remaining=%d", commissioned,
                 fabrics, window, remaining);
        snprintf(buf, sizeof(buf),
                 "@A|PAIR|state|commissioned=%d|fabrics=%u|window=%d|remaining=%d", commissioned,
                 fabrics, window, remaining);
        agentProtocolWriteLine(buf);
        return;
    }
    if (isOpen) {
        pair_window_work_t w;
        if (!pairWindowWorkRun(PAIR_OP_OPEN, &w)) {
            ESP_LOGE(TAG, "PAIR_OPEN_FAILED reason=internal err=work_timeout");
            agentSendErr("PAIR", "internal");
            return;
        }
        if (w.commissioned) {
            ESP_LOGW(TAG, "PAIR_OPEN_REJECTED reason=commissioned fabrics=%u window=%d",
                     w.fabrics, w.window_now);
            agentSendErr("PAIR", "commissioned");
            return;
        }
        if (w.open_err != 0) {
            ESP_LOGE(TAG, "PAIR_OPEN_FAILED reason=internal err=%ld",
                     w.open_err);
            agentSendErr("PAIR", "internal");
            return;
        }
        ESP_LOGI(TAG, "PAIR_OPEN ok window=1 remaining=%d already=%d", w.remaining,
                 w.already ? 1 : 0);
        snprintf(buf, sizeof(buf), "@A|PAIR|ok|window=1|remaining=%d", w.remaining);
        agentProtocolWriteLine(buf);
        return;
    }
    // CLOSE: закрыть окно (если уже закрыто — идемпотентный ok). 0.7.3: в CHIP-потоке.
    {
        pair_window_work_t w;
        if (!pairWindowWorkRun(PAIR_OP_CLOSE, &w)) {
            ESP_LOGE(TAG, "PAIR_CLOSE_FAILED reason=internal err=work_timeout");
            agentSendErr("PAIR", "internal");
            return;
        }
    }
    ESP_LOGI(TAG, "PAIR_CLOSE ok window=0");
    agentProtocolWriteLine("@A|PAIR|ok|window=0|remaining=0");
}

// @A|RESET|PAIRING (Matter fabrics/KVS; alice_agent/настройки/wifi_token сохраняются;
// USB и AUTH-TCP) / @A|RESET|FULL (Matter + alice_agent + wifi_token + настройки; ТОЛЬКО USB).
// Ответ до ребута: @A|RESET|ok|kind=pairing|reboot=1 / kind=full|reboot=1.
// Ошибки: ERR cmd=RESET reason=bad_arg|usb_only|not_ready|nvs|internal.
static void agentHandleResetCommand(char **fields, size_t fieldCount, AgentLinkSource src)
{
    const char *kind = (fieldCount >= 3) ? fields[2] : "";
    const bool isPairing = (strcmp(kind, "PAIRING") == 0);
    const bool isFull = (strcmp(kind, "FULL") == 0);
    const char *kindName = isFull ? "full" : "pairing";
    if (!isPairing && !isFull) {
        agentSendErr("RESET", "bad_arg");
        return;
    }
    if (isFull && src != AGENT_SRC_USB) {
        // Полный сброс стирает wifi_token — только по физически доверенному USB.
        ESP_LOGW(TAG, "RESET_REJECTED kind=full reason=usb_only src=tcp");
        agentSendErr("RESET", "usb_only");
        return;
    }
    /* 0.7.0 (N4 ревью 0.6.0): атомарный claim ДО NVS-шагов. Раньше проверка и установка
     * gResetInProgress были разнесены, и одновременные RESET из USB- и TCP-задачи могли
     * пройти оба (дубль ok / второй таймер / неожиданный FULL-эффект). Теперь claim
     * неделим; при любом abort ниже claim снимается, при успехе остаётся до ребута. */
    bool expected = false;
    if (!__atomic_compare_exchange_n(&gResetInProgress, &expected, true, false,
                                     __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        ESP_LOGW(TAG, "RESET_REJECTED kind=%s reason=in_progress", kindName);
        agentSendErr("RESET", "internal");
        return;
    }
    if (!gMatterStarted || gResetTimer == nullptr) {
        ESP_LOGW(TAG, "RESET_ABORTED kind=%s reason=not_ready", kindName);
        __atomic_store_n(&gResetInProgress, false, __ATOMIC_RELEASE);
        agentSendErr("RESET", "not_ready");
        return;
    }
    ESP_LOGI(TAG, "RESET_REQUESTED kind=%s src=%s", kindName,
             src == AGENT_SRC_USB ? "usb" : "tcp");

    // NVS-шаги ДО ответа/ребута: при ошибке — abort без сброса (подход M3: сначала
    // убедиться, что стёрто, и только потом отвечать ok/перезагружаться).
    if (isFull) {
        // 1) wifi_token (alice_agent/wifi_token) — как BOOT 5 с; RAM-копия обнуляется всегда.
        const esp_err_t tokErr = agentEraseWifiTokenForReset("RESET_FULL");
        if (tokErr != ESP_OK) {
            ESP_LOGE(TAG, "RESET_ABORTED kind=full reason=nvs step=token err=%d",
                     static_cast<int>(tokErr));
            __atomic_store_n(&gResetInProgress, false, __ATOMIC_RELEASE);
            agentSendErr("RESET", "nvs");
            return;
        }
        // 2) alice_agent целиком: WOL MAC / HID / настройки (wifi_token уже стёрт шагом 1).
        const esp_err_t cfgErr = agentNvsEraseNamespace(kAgentNvsNamespace, "RESET_FULL");
        if (cfgErr != ESP_OK) {
            ESP_LOGE(TAG, "RESET_ABORTED kind=full reason=nvs step=alice_agent err=%d",
                     static_cast<int>(cfgErr));
            __atomic_store_n(&gResetInProgress, false, __ATOMIC_RELEASE);
            agentSendErr("RESET", "nvs");
            return;
        }
        // RAM-копия настроек — к дефолтам (на случай, если сброс дальше не состоится).
        {
            esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
            gAgentCfg = AgentConfig{false, {0, 0, 0, 0, 0, 0}, true,
                                    static_cast<uint8_t>(kAgentHidSpace), true};
        }
    }
    // 3) Matter data-model NVS (esp_matter_kvs): стираем сами, чтобы ошибку NVS увидеть
    //    ДО ответа ok (esp_matter::factory_reset() вернул бы её, но всё равно запланировал
    //    ребут). При ошибке — abort без сброса/ребута.
    const esp_err_t mErr =
        agentNvsEraseNamespace("esp_matter_kvs", isFull ? "RESET_FULL" : "RESET_PAIRING");
    if (mErr != ESP_OK) {
        ESP_LOGE(TAG, "RESET_ABORTED kind=%s reason=nvs step=matter_kvs err=%d", kindName,
                 static_cast<int>(mErr));
        __atomic_store_n(&gResetInProgress, false, __ATOMIC_RELEASE);
        agentSendErr("RESET", "nvs");
        return;
    }

    // Всё стёрто. 0.7.0 (N5 ревью 0.6.0): СНАЧАЛА взводим таймер ребута и только потом
    // ставим ok в очередь. При ошибке старта таймера клиент получит только ERR internal
    // (а не ok + ERR), ребута не будет; NVS уже стёрт. Ответ уходит в очередь USB CDC /
    // TCP TX и успевает уйти до ребута: таймер (500 мс) даёт транспорту дренировать очередь.
    gResetRequestedMs = agentNowMs();
    snprintf(gResetPendingKind, sizeof(gResetPendingKind), "%s", kindName);
    const esp_err_t timerErr =
        esp_timer_start_once(gResetTimer, static_cast<uint64_t>(kResetRebootDelayMs) * 1000ULL);
    if (timerErr != ESP_OK) {
        ESP_LOGE(TAG, "RESET_ABORTED kind=%s reason=internal err=%d (timer_start)", kindName,
                 static_cast<int>(timerErr));
        __atomic_store_n(&gResetInProgress, false, __ATOMIC_RELEASE);
        agentSendErr("RESET", "internal");
        return;
    }
    char ack[64];
    snprintf(ack, sizeof(ack), "@A|RESET|ok|kind=%s|reboot=1", kindName);
    agentProtocolWriteLine(ack);
    ESP_LOGI(TAG, "RESET_SCHEDULED kind=%s reboot_delay_ms=%u", kindName,
             static_cast<unsigned>(kResetRebootDelayMs));
}

static void handleSerialLine(char *line)
{
    // OTA (0.3.0): строки @A|OTA|... уходят в задачу `ota` (очередь, без блокировки
    // RX-задачи); все ответы/ошибки OTA формирует она. Если OTA недоступен
    // (модуль не инициализирован) — ERR unavailable.
    if (strncmp(line, "@A|OTA|", 7) == 0) {
        if (!ota_update_submit_line(line)) {
            agentProtocolWriteLine("@A|OTA|ERR|code=unavailable");
        }
        return;
    }
    if (strncmp(line, "@A|", 3) == 0) {
        // Протокол агента (proto=2): разбор в agentHandleProtocolLine().
        agentHandleProtocolLine(line);
        return;
    }
    if (strcmp(line, "STATE ON") == 0 || strcmp(line, "STATE OFF") == 0) {
        // Legacy-синоним @A|STATE|ON/OFF (docs/protocol.md):
        // локальный отчёт ПК, не команда — MAIN_OFF/пробуждение не запускает.
        const bool on = (strcmp(line, "STATE ON") == 0);
        const bool before = gPcOn;
        agentHandleAgentState(on, "legacy");
        if (before == on) {
            ESP_LOGI(TAG, "PC_STATE_REPORTED %s err=0 unchanged=1", on ? "ON" : "OFF");
        }
        return;
    }
    if (strncmp(line, "TYPE ", 5) == 0) {
        // "TYPE 0x0028 [rev]" — выбрать Matter-тип, стереть Matter/factory
        // данные и перезагрузиться. RTC-память с выбранным типом сохраняется.
        char *end = nullptr;
        unsigned long id = strtoul(line + 5, &end, 0);
        if (end == line + 5 || id == 0) {
            ESP_LOGW(TAG, "TYPE_INVALID");
            return;
        }
        uint8_t revision = defaultDeviceTypeRevision(static_cast<uint32_t>(id));
        while (*end == ' ') {
            ++end;
        }
        if (*end != '\0') {
            char *revEnd = nullptr;
            unsigned long rev = strtoul(end, &revEnd, 0);
            if (revEnd != end && rev >= 1 && rev <= 255) {
                revision = static_cast<uint8_t>(rev);
            } else {
                ESP_LOGW(TAG, "TYPE_REV_INVALID default=%u", revision);
            }
        }
        // 0.4.2 (M5/M3): сначала стереть Wi-Fi токен (с повтором); RTC-тип и лог
        // TYPE_SET ... reset=1 пишем ТОЛЬКО после успешного стирания — при
        // TYPE_ABORTED прежний тип в RTC сохраняется (следующий ручной ребут не
        // применит новый тип без factory reset). alice_agent (WOL MAC/HID) не трогаем.
        const esp_err_t tokErr = agentEraseWifiTokenForReset("TYPE");
        if (tokErr != ESP_OK) {
            ESP_LOGE(TAG, "TYPE_ABORTED reason=token_erase_failed err=%d rtc_written=0",
                     static_cast<int>(tokErr));
            agentSendErr("TYPE", "token_erase_failed");
            return;
        }
        gRtcDeviceTypeMagic = kDeviceTypeTestMagic;
        gRtcDeviceTypeId = static_cast<uint32_t>(id);
        gRtcDeviceTypeVersion = revision;
        ESP_LOGI(TAG, "TYPE_SET id=0x%04X rev=%u reset=1", static_cast<unsigned>(id), revision);
        esp_err_t resetErr = esp_matter::factory_reset();
        ESP_LOGI(TAG, "FACTORY_RESET_REQUESTED err=%d", static_cast<int>(resetErr));
        return;
    } else {
        ESP_LOGW(TAG, "SERIAL_UNKNOWN command");
    }
}

// ---- Кнопка BOOT (GPIO0): сброс сопряжения удержанием ~5 с ----------------
// На ESP32-S3 Super Mini две кнопки: BOOT (GPIO0, active low) и RESET (EN).
// RESET — аппаратный сброс, прошивкой не читается. BOOT+RESET при включении —
// ROM download mode (прошивка), прошивка в него не вмешивается.
// В рабочей прошивке отдельная задача опрашивает GPIO0 (внутренняя подтяжка
// вверх, антидребезг): удержание kBootButtonHoldMs -> лог BUTTON_FACTORY_RESET,
// best-effort событие @A|EV|FACTORY_RESET|reason=button через общий вывод,
// esp_matter::factory_reset() (как в TYPE-пути; RTC-тип не трогаем) и штатная
// перезагрузка (DoFactoryReset -> esp_restart). Кнопка, удерживаемая с момента
// старта, игнорируется до отпускания: новое нажатие считается только после
// отпускания. Короткое нажатие в v1 не назначено (резерв под multi-fabric).
static constexpr int kBootButtonGpio = 0;
static constexpr uint32_t kBootButtonPollMs = 30;
static constexpr int64_t kBootButtonDebounceMs = 60;
static constexpr int64_t kBootButtonHoldMs = 5000;
static constexpr uint32_t kBootButtonTaskStack = 4096;
static constexpr UBaseType_t kBootButtonTaskPriority = 3;

static void bootButtonTask(void *arg)
{
    (void)arg;
    gpio_config_t io = {};
    io.pin_bit_mask = (1ULL << kBootButtonGpio);
    io.mode = GPIO_MODE_INPUT;
    io.pull_up_en = GPIO_PULLUP_ENABLE;
    io.pull_down_en = GPIO_PULLDOWN_DISABLE;
    io.intr_type = GPIO_INTR_DISABLE;
    const esp_err_t gpioErr = gpio_config(&io);
    if (gpioErr != ESP_OK) {
        ESP_LOGE(TAG, "BUTTON_BOOT_GPIO_FAILED err=%d", static_cast<int>(gpioErr));
        vTaskDelete(nullptr);
        return;
    }
    const gpio_num_t pin = static_cast<gpio_num_t>(kBootButtonGpio);
    // После старта кнопка должна быть отпущена и нажата заново. Если GPIO0
    // удерживается при запуске задачи (нажата при старте/сразу после ROM),
    // ждём отпускания, чтобы не принять удержание за новое нажатие.
    if (gpio_get_level(pin) == 0) {
        ESP_LOGW(TAG, "BUTTON_BOOT_HELD_AT_BOOT waiting_release=1");
        while (gpio_get_level(pin) == 0) {
            vTaskDelay(pdMS_TO_TICKS(kBootButtonPollMs));
        }
        ESP_LOGI(TAG, "BUTTON_BOOT_ARMED after_boot_hold=1");
    } else {
        ESP_LOGI(TAG, "BUTTON_BOOT_ARMED");
    }
    bool stablePressed = false;
    bool fired = false;
    bool resetStarted = false;   // 0.4.1 (M3): reset реально запущен (токен стёрт)
    int64_t candidateSince = 0;
    int64_t pressStartMs = 0;
    while (true) {
        const bool rawLow = (gpio_get_level(pin) == 0);
        const int64_t now = agentNowMs();
        if (rawLow) {
            if (!stablePressed) {
                if (candidateSince == 0) {
                    candidateSince = now;
                } else if ((now - candidateSince) >= kBootButtonDebounceMs) {
                    stablePressed = true;
                    pressStartMs = candidateSince; // удержание считаем от первого низкого уровня
                    led_status_set_button_hold(true);
                    ESP_LOGI(TAG, "BUTTON_BOOT_PRESSED hold_ms=%lld",
                             static_cast<long long>(kBootButtonHoldMs));
                }
            }
            if (stablePressed && !fired && (now - pressStartMs) >= kBootButtonHoldMs) {
                fired = true;
                // 0.4.1 (M3): сначала стереть Wi-Fi токен (с повтором); при ошибке NVS
                // factory reset НЕ выполняем — старый токен остался бы действительным.
                // Индикация сброса и событие агенту — только после успешного стирания.
                const esp_err_t tokErr = agentEraseWifiTokenForReset("BUTTON_FACTORY_RESET");
                if (tokErr != ESP_OK) {
                    ESP_LOGE(TAG, "BUTTON_FACTORY_RESET_ABORTED reason=token_erase_failed err=%d",
                             static_cast<int>(tokErr));
                    // fired=true: повтор — только после отпускания и нового удержания.
                } else {
                    resetStarted = true;
                    led_status_set_factory_reset();
                    ESP_LOGI(TAG, "BUTTON_FACTORY_RESET");
                    // Best effort: уведомить агента после успешного стирания токена
                    // (в Wi-Fi-only TCP-клиент к этому моменту закрывается token_changed —
                    // EV может не дойти; по USB — доставляется).
                    agentProtocolWriteLine("@A|EV|FACTORY_RESET|reason=button");
                    vTaskDelay(pdMS_TO_TICKS(150));
                    const esp_err_t resetErr = esp_matter::factory_reset();
                    ESP_LOGI(TAG, "FACTORY_RESET_REQUESTED err=%d", static_cast<int>(resetErr));
                    // Дальше штатный путь factory_reset сам стирает pairing и
                    // перезагружает устройство (DoFactoryReset -> esp_restart).
                    // Пока кнопка удерживается, повторно не срабатываем.
                }
            }
        } else {
            candidateSince = 0;
            if (stablePressed) {
                const int64_t held = now - pressStartMs;
                stablePressed = false;
                led_status_set_button_hold(false);
                if (fired) {
                    // Сброс уже запущен (или прерван из-за ошибки стирания токена);
                    // новое удержание (после отпускания) снова разрешено.
                    if (resetStarted) {
                        ESP_LOGW(TAG, "BUTTON_BOOT_RELEASED_AFTER_RESET held_ms=%lld",
                                 static_cast<long long>(held));
                    } else {
                        ESP_LOGW(TAG, "BUTTON_BOOT_RELEASED_AFTER_ABORT held_ms=%lld",
                                 static_cast<long long>(held));
                    }
                    fired = false;
                    resetStarted = false;
                } else {
                    // Короткое нажатие в v1 ничего не делает (резерв).
                    ESP_LOGI(TAG, "BUTTON_BOOT_RELEASED held_ms=%lld short=1",
                             static_cast<long long>(held));
                }
            }
        }
        vTaskDelay(pdMS_TO_TICKS(kBootButtonPollMs));
    }
}

// Приём строк от ПК-агента на этапе B — в usb_link (TinyUSB CDC, задача
// alice_usb), колбэк usb_link_start(handleSerialLine); разбор строки —
// handleSerialLine/agentHandleProtocolLine без изменений.

// LED-индикация OTA (если LED принят): жёлто-белое быстрое мигание на время сессии.
// Порядок ota_led_event_t (ota_update.h) совпадает с led_ota_event_t (led_status.h).
static void otaLedCallback(ota_led_event_t event)
{
    led_status_ota_event(static_cast<led_ota_event_t>(event));
}

extern "C" void app_main(void)
{
    // 0.7.5 (F2): причина последнего сброса; ранний лог обычно уходит в UART0.
    gBootResetReason = esp_reset_reason();
    ESP_LOGI(TAG, "RESET_REASON %s raw=%d phase=boot", resetReasonName(gBootResetReason),
             static_cast<int>(gBootResetReason));

    // Временный отладочный режим: connectedhomeip собирается с CHIP_DETAIL_LOGGING,
    // а по умолчанию оставляем обычный уровень; подробно логируем только
    // DataManagement, чтобы видеть TLV-пути Read/Subscribe запросов Яндекса.
    esp_log_level_set("*", ESP_LOG_INFO);
    esp_log_level_set("chip[DMG]", ESP_LOG_DEBUG);
    esp_log_level_set("chip[IM]", ESP_LOG_DEBUG);

    esp_err_t err = nvs_flash_init();
    if (err == ESP_ERR_NVS_NO_FREE_PAGES || err == ESP_ERR_NVS_NEW_VERSION_FOUND) {
        ESP_ERROR_CHECK(nvs_flash_erase());
        err = nvs_flash_init();
    }
    ESP_ERROR_CHECK(err);

    // Этап B: TinyUSB composite CDC ACM + HID (USB Serial/JTAG отключён —
    // общий USB PHY). Инициализация до Matter: логи после монтирования идут
    // в CDC; ошибка USB не роняет прошивку (Matter/WOL работают, HID — нет).
    const esp_err_t usb_err = usb_link_init();
    if (usb_err != ESP_OK) {
        ESP_LOGE(TAG, "USB_UNAVAILABLE err=%d", static_cast<int>(usb_err));
    }

    ESP_ERROR_CHECK(esp_efuse_mac_get_default(gDeviceMac));
    buildSerialNumber();
    loadDeviceTypeSelection();
    // Конфиг агента (WOL MAC/HID) из NVS и рантайм протокола/пробуждения —
    // до создания эндпоинтов: префикс @A| должен быть готов к первому HELLO.
    agentLoadConfig();
    agentInitRuntime();

    // Провайдер можно и нужно задать заранее: он читается только при
    // инициализации Matter в esp_matter::start().
    esp_matter::set_custom_device_instance_info_provider(&gDeviceInfoProvider);
    // 0.5.0: свои setup-параметры (disc 1443, passcode 59371482,
    // SPAKE2+ salt/1000/verifier) — иначе BLE adv/QR/PASE использовали бы
    // тестовые 0xF00/20202021. Секреты (passcode/verifier) в лог не пишем.
    esp_matter::set_custom_commissionable_data_provider(&gCommissionableDataProvider);
    ESP_LOGI(TAG, "SETUP_PARAMS_CUSTOM vendor=%s disc=%u passcode_len=%u iter=%u verifier_len=%u",
             kVendorName, static_cast<unsigned>(kSetupDiscriminator),
             8u, static_cast<unsigned>(kSetupSpake2pIterations),
             static_cast<unsigned>(sizeof(kSetupSpake2pVerifier)));
    chip::DeviceLayer::SetDiagnosticDataProvider(&gAliceDiagnosticProvider);

    node::config_t node_config;
    snprintf(node_config.root_node.basic_information.node_label,
             sizeof(node_config.root_node.basic_information.node_label), "%s", kNodeLabel);

    node_t *node = node::create(&node_config, app_attribute_update_cb, app_identification_cb);
    if (node == nullptr) {
        ESP_LOGE(TAG, "NODE_CREATE_FAILED");
        return;
    }

    setupBasicInformationExtras();
    setupNodeLabelPersistence();
    setupDiagnostics();

    const bool power_ok = createMainEndpoint(node) == ESP_OK;
    // ep2 (Speaker 0x0022 / LevelControl / громкость) удалён из продукта
    // (ADR-0004). Чтобы Mode Select и лампы сохранили ID 3 и 4/5/6, id=2
    // резервируется пустым destroyable-эндпоинтом и освобождается после start().
    gReservedEndpoint2 = endpoint::create(node, ENDPOINT_FLAG_DESTROYABLE, nullptr);
    // Mode Select создаём строго после ep2, чтобы получить endpoint id = 3.
    const bool modes_ok = createModeSelectEndpoint(node) == ESP_OK;
    // Action-эндпоинты ep4–6 (радиогруппа выбора режима) — строго после ep3.
    const bool actions_ok = createActionEndpoints(node) == ESP_OK;
    const bool reserve_ok = gReservedEndpoint2 != nullptr;
    bool endpoints_ok = power_ok && reserve_ok && modes_ok && actions_ok;
    if (!endpoints_ok) {
        ESP_LOGE(TAG, "ENDPOINTS_INCOMPLETE power=%d reserve=%d modes=%d actions=%d", power_ok,
                 reserve_ok ? 1 : 0, modes_ok, actions_ok);
    }

    ESP_LOGI(TAG, "ALICE_IDF_BOOT vendor=%s product=%s", kVendorName, kProductName);

    ESP_ERROR_CHECK(esp_matter::start(app_event_cb));
    gMatterStarted = true;   // 0.6.0: @A|PAIR / @A|RESET доступны только после старта Matter
    // 0.7.5 (F2): причина сброса после старта Matter (не должна меняться).
    gBootResetReasonAfterStart = static_cast<int>(esp_reset_reason());
    ESP_LOGI(TAG, "RESET_REASON %s raw=%d after_start=%d phase=started", resetReasonName(gBootResetReason),
             static_cast<int>(gBootResetReason), gBootResetReasonAfterStart);

    // Резервный id=2 больше не нужен: освобождаем слот (PartsList [1,3,4,5,6]).
    // destroy() берёт стек-лок, поэтому только после start().
    if (gReservedEndpoint2 != nullptr) {
        const esp_err_t rerr = endpoint::destroy(node, gReservedEndpoint2);
        ESP_LOGI(TAG, "ENDPOINT_RESERVED_ID2_RELEASED err=%d", static_cast<int>(rerr));
        gReservedEndpoint2 = nullptr;
        if (rerr != ESP_OK) {
            // M4: ошибка освобождения id=2 не молча — учитываем в статусе эндпоинтов.
            endpoints_ok = false;
            ESP_LOGE(TAG, "ENDPOINTS_INCOMPLETE reserve_release_err=%d", static_cast<int>(rerr));
        }
    }
    ESP_LOGI(TAG, "HEAP_FREE_AFTER_START %u", static_cast<unsigned>(esp_get_free_heap_size()));
    restoreActionSelectionFromModeSelect();

    // Boot: pc := 0, pending := 0, lastOn := 0 (ADR-0004 §4). OnOff ep1
    // NONVOLATILE — принудительно приводим его к фактическому состоянию «ПК
    // выключен», а не восстанавливаем из NVS; агент затем пришлёт STATE|ON.
    {
        esp_matter::lock::ScopedChipStackLock lock(portMAX_DELAY);
        gPcOn = false;
        gPcPending = false;
        gLastAgentOnMs = 0;
        gWakeDeadlineMs = 0;
        gWakeNextRetryMs = 0;
        gWakeAttempt = 0;
    }
    (void)agentSetPcState(false);
    agentSendState();
    agentStartTicker();

    // Этап B: транспорт протокола — TinyUSB CDC. Задача usb_link создаётся
    // после старта Matter (колбэк может обновлять атрибуты); HELLO/STATE
    // сразу ставятся в TX-очередь и уйдут при монтировании/открытии порта.
    if (usb_err == ESP_OK) {
        if (usb_link_start(handleSerialLine) != ESP_OK) {
            ESP_LOGE(TAG, "USB_LINK_START_FAILED");
        }
    }
    // Wi‑Fi транспорт (0.4.0/0.4.1): TCP 3232 + UDP discovery + AUTH (HMAC) +
    // токен в NVS; USB приоритетен по mount (alice_net_active()). Стартуем ДО boot
    // HELLO/STATE, чтобы HELLO ...|net=1|net_ver=1 отражал фактический статус (N3);
    // ошибка старта не фатальна — USB/Matter/WOL/HID продолжают работать.
    const esp_err_t net_err = alice_net_start(agentHandleNetLine);
    gNetReady = (net_err == ESP_OK);
    if (net_err != ESP_OK) {
        ESP_LOGE(TAG, "NET_START_FAILED err=%d", static_cast<int>(net_err));
    }
    if (usb_err == ESP_OK) {
        agentSendHello();
        agentSendState();
    }
    // LED-индикация: WS2812 GRB на GPIO48, отдельная задача; только
    // читает состояние (link/pc/pending/wake/button). После factory reset или
    // старта без фабрик — синее мигание (сопряжение); при ошибке USB — красное.
    if (led_status_init() == ESP_OK) {
        const bool commissioned = (chip::Server::GetInstance().GetFabricTable().FabricCount() > 0);
        if (usb_err != ESP_OK) {
            led_status_set_link(LED_LINK_ERROR);
        } else {
            led_status_set_link(commissioned ? LED_LINK_ONLINE : LED_LINK_PAIRING);
        }
        ESP_LOGI(TAG, "LED_LINK %s commissioned=%d usb_ok=%d",
                 (usb_err != ESP_OK) ? "error" : (commissioned ? "online" : "pairing"),
                 commissioned ? 1 : 0, usb_err == ESP_OK ? 1 : 0);
    }
    // Кнопка BOOT (GPIO0) — сброс сопряжения удержанием ~5 с; отдельная
    // задача, не блокирует Matter/Wi-Fi/USB и не зависит от транспорта.
    if (xTaskCreate(bootButtonTask, "boot_button", kBootButtonTaskStack, nullptr,
                    kBootButtonTaskPriority, nullptr) != pdPASS) {
        ESP_LOGE(TAG, "BUTTON_TASK_CREATE_FAILED");
    }
    // OTA (0.3.0): очередь/задача и rollback-валидация. Вызов в КОНЦЕ
    // app_main: после Matter start, эндпоинтов, задач и usb_link_init (ошибка USB
    // не фатальна). Валидация через 15 с не зависит от USB/агента/Wi-Fi/pairing.
    if (ota_update_init(agentProtocolWriteLine, otaLedCallback) != ESP_OK) {
        ESP_LOGE(TAG, "OTA_INIT_FAILED");
    }
}
