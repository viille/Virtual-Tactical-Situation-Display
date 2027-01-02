#include <MSFS/MSFS.h>
#include <MSFS/MSFS_CommBus.h>
#include <MSFS/MSFS_Vars.h>
#include <SimParamArrayHelper.h>

#include <rapidjson/document.h>
#include <rapidjson/stringbuffer.h>
#include <rapidjson/writer.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <ctime>
#include <deque>
#include <string>
#include <utility>
#include <vector>

namespace {

using SteadyClock = std::chrono::steady_clock;
using JsonAllocator = rapidjson::Document::AllocatorType;

constexpr char kRequestEvent[] = "VTSD_AAR_REQUEST";
constexpr char kResponseEvent[] = "VTSD_AAR_RESPONSE";
constexpr char kBridgeVersion[] = "1.2.2";
constexpr int kProtocolVersion = 2;
constexpr int kMaximumTankIndex = 64;
constexpr int kMaximumTankIndexGap = 20;
constexpr double kMaximumSupplyTankGallons = 2;
constexpr double kPoundsToKg = 0.45359237;
constexpr double kEpsilon = 0.0001;

constexpr size_t kMaximumOperations = 256;
constexpr double kMaximumFlowSeconds = 5;
constexpr double kFlowStepSeconds = 0.05;
// VTSD names the time after which it no longer waits for the result. This is the upper limit for it.
constexpr double kMaximumOperationLifetimeSeconds = 40;
// A short read failure, for example while the aircraft reloads its systems, does not end an operation or change the fuel system.
constexpr int kMaximumReadFailures = 5;
constexpr double kWriteProbeRetrySeconds = 10;

// Coarser than the normal flow: while the aircraft's own refueling runs, its engines burn no fuel.
constexpr double kNativeStepSeconds = 0.25;
constexpr double kNativeMinimumStepKg = 2;
constexpr double kNativeStepTimeoutSeconds = 5;
constexpr double kNativeRefuelHoldSeconds = 0.5;
constexpr double kNativeRestoreRetrySeconds = 1;
constexpr int kNativeRestoreAttempts = 10;
constexpr double kNativeInstantRate = 2;

enum class FuelSystem { Unknown, Legacy, Modern };

struct Tank {
    std::string id;
    int index = 0; // 0 for the named tanks of a legacy fuel system.
    FsAVarId quantityVar = 0;
    double quantityGallons = 0;
    double capacityGallons = 0;
    double unusableGallons = 0; // MSFS leaves this part out of the quantity that it reports, but a write sets the whole content.
    int priority = 0; // As in flight_model.cfg: a higher value is filled first and emptied last.
};

using TankLayout = std::vector<std::pair<std::string, double>>;

struct FuelState {
    FuelSystem system = FuelSystem::Unknown;
    double kgPerGallon = 0;
    double totalKg = 0;
    double capacityKg = 0;
    bool isAirbus = false; // The five tanks of the A32NX family.
    std::vector<Tank> tanks;
};

using TankPriorities = std::vector<std::pair<std::string, int>>;

// What writing the current values back has shown for one tank layout.
struct WriteProbe {
    TankLayout layout;
    bool writable = false;
    bool changedFuel = false; // A tank did not keep its quantity. Repeating the probe could drain it.
    SteadyClock::time_point at{};
    std::string reason;
    std::vector<std::string> lines;
};

// A portion of fuel. It ends by itself, so a VTSD that stops answering never leaves a transfer running.
struct Operation {
    std::string id;
    std::string method;
    std::string state = "Running";
    std::string reason;
    TankLayout layout;
    TankPriorities priorities;
    std::vector<double> nativeTargets; // Gallons that the aircraft was asked for and has not reached yet.
    double nativeStepKg = 0;
    double requestedKg = 0;
    double writtenKg = 0;
    double flowSeconds = 0;
    double elapsedSeconds = 0;
    double sinceStepSeconds = 0;
    double waitedSeconds = 0;
    double lifetimeSeconds = 0;
    int readFailures = 0;
    SteadyClock::time_point startedAt{};
};

// The refuel function of the A32NX family (FlyByWire A32NX, Headwind A339X). Its engine control puts back the previous fuel
// quantities after any change, unless a refueling at the instant rate is under way (EngineControlA32NX.cpp, "Fuel tampering").
// That rate is borrowed and must always be given back.
struct NativeRefuel {
    bool borrowed = false;
    double crewRate = 0;
    FsLVarId started = FS_VAR_INVALID_ID;
    FsLVarId rate = FS_VAR_INVALID_ID;
    std::array<FsLVarId, 5> targets{};
    int restoreAttempts = 0;
    double sinceRestoreSeconds = 0;
    bool hadNoEffect = false;
};

struct NamedTank {
    const char* id;
    const char* quantityName;
    const char* capacityName;
    int priority = 2; // Used when the order of the aircraft is not known: the wings are filled before the fuselage.
    FsAVarId quantityVar = 0;
    FsAVarId capacityVar = 0;
};

FsAVarId g_newFuelSystem = 0;
FsAVarId g_unlimitedFuel = 0;
FsAVarId g_tankQuantity = 0;
FsAVarId g_tankCapacity = 0;
FsAVarId g_tankWholeCapacity = 0;
FsAVarId g_fuelWeightPerGallon = 0;
FsAVarId g_totalQuantity = 0;
FsAVarId g_totalQuantityWithUnusable = 0;
FsAVarId g_totalCapacity = 0;
FsUnitId g_boolUnit = -1;
FsUnitId g_numberUnit = -1;
FsUnitId g_gallonsUnit = -1;
FsUnitId g_poundsUnit = -1;
bool g_registered = false;

FuelSystem g_fuelSystem = FuelSystem::Unknown;
int g_readFailures = 0;
std::string g_readDiagnostic = "fuel state has not been checked";
WriteProbe g_probe;
TankLayout g_airbusLayout; // The tanks that were found to match the named variables.
NativeRefuel g_native;
std::deque<Operation> g_operations;
bool g_operationRunning = false; // The running operation is always the last one.

NamedTank g_namedTanks[] = {
    { "center", "FUEL TANK CENTER QUANTITY", "FUEL TANK CENTER CAPACITY", 1 },
    { "center2", "FUEL TANK CENTER2 QUANTITY", "FUEL TANK CENTER2 CAPACITY", 1 },
    { "center3", "FUEL TANK CENTER3 QUANTITY", "FUEL TANK CENTER3 CAPACITY", 1 },
    { "external1", "FUEL TANK EXTERNAL1 QUANTITY", "FUEL TANK EXTERNAL1 CAPACITY", 1 },
    { "external2", "FUEL TANK EXTERNAL2 QUANTITY", "FUEL TANK EXTERNAL2 CAPACITY", 1 },
    { "left-aux", "FUEL TANK LEFT AUX QUANTITY", "FUEL TANK LEFT AUX CAPACITY" },
    { "left-main", "FUEL TANK LEFT MAIN QUANTITY", "FUEL TANK LEFT MAIN CAPACITY" },
    { "left-tip", "FUEL TANK LEFT TIP QUANTITY", "FUEL TANK LEFT TIP CAPACITY" },
    { "right-aux", "FUEL TANK RIGHT AUX QUANTITY", "FUEL TANK RIGHT AUX CAPACITY" },
    { "right-main", "FUEL TANK RIGHT MAIN QUANTITY", "FUEL TANK RIGHT MAIN CAPACITY" },
    { "right-tip", "FUEL TANK RIGHT TIP QUANTITY", "FUEL TANK RIGHT TIP CAPACITY" }
};

// The A330 and A32NX families have these five tanks in this order.
constexpr std::array<const char*, 5> kAirbusTankIds{ "center", "left-main", "right-main", "left-aux", "right-aux" };
constexpr std::array<int, 5> kAirbusPriorities{ 1, 2, 2, 3, 3 };
constexpr std::array<const char*, 5> kAirbusTargetVars{ "A32NX_FUEL_CENTER_DESIRED", "A32NX_FUEL_LEFT_MAIN_DESIRED",
    "A32NX_FUEL_RIGHT_MAIN_DESIRED", "A32NX_FUEL_LEFT_AUX_DESIRED", "A32NX_FUEL_RIGHT_AUX_DESIRED" };

std::string Format(const char* format, ...) {
    char buffer[512]{};
    va_list arguments;
    va_start(arguments, format);
    std::vsnprintf(buffer, sizeof(buffer), format, arguments);
    va_end(arguments);
    return buffer;
}

void Log(const std::string& message) { std::fprintf(stderr, "[VTSD AAR Bridge] %s\n", message.c_str()); }

double SecondsSince(SteadyClock::time_point time) { return std::chrono::duration<double>(SteadyClock::now() - time).count(); }

double UnixMilliseconds() {
    return static_cast<double>(std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count());
}

std::string TimestampUtc() {
    const auto milliseconds = static_cast<long long>(UnixMilliseconds());
    const auto seconds = static_cast<std::time_t>(milliseconds / 1000);
    const std::tm* utc = std::gmtime(&seconds);
    char buffer[32]{};
    if (utc == nullptr || std::strftime(buffer, sizeof(buffer), "%Y-%m-%dT%H:%M:%S", utc) == 0) return "";
    return Format("%s.%03dZ", buffer, static_cast<int>(milliseconds % 1000));
}

// ---- Simulator variables

struct ParamArray {
    FsVarParamArray value{};
    bool created = false;
    explicit ParamArray(int index) {
        if (index == 0) return;
        value = FsCreateParamArray("i", static_cast<unsigned int>(index));
        created = true;
    }
    ~ParamArray() { if (created) FsDestroyParamArray(&value); }
    ParamArray(const ParamArray&) = delete;
    ParamArray& operator=(const ParamArray&) = delete;
};

bool ReadVar(FsAVarId id, FsUnitId unit, int index, double& value, const char* name, std::string& diagnostic) {
    if (id == 0 || unit < 0) {
        diagnostic = Format("%s is unavailable: %s", id == 0 ? "variable" : "unit", name);
        return false;
    }
    ParamArray params(index);
    const auto error = fsVarsAVarGet(id, unit, params.value, &value, FS_OBJECT_ID_USER_AIRCRAFT);
    if (error == FS_VAR_ERROR_NONE && std::isfinite(value)) return true;
    diagnostic = Format("read failed: %s index=%d error=%u", name, index, static_cast<unsigned int>(error));
    return false;
}

enum class WriteResult { Confirmed, NotConfirmed, Refused };

WriteResult WriteTank(const Tank& tank, double gallons, double& readBack, std::string& diagnostic) {
    if (tank.quantityVar == 0 || g_gallonsUnit < 0) {
        diagnostic = "the tank variable is unavailable: " + tank.id;
        return WriteResult::Refused;
    }
    FsVarError error = FS_VAR_ERROR_NONE;
    {
        ParamArray params(tank.index);
        error = fsVarsAVarSet(tank.quantityVar, g_gallonsUnit, params.value, gallons + tank.unusableGallons, FS_OBJECT_ID_USER_AIRCRAFT);
    }
    if (error != FS_VAR_ERROR_NONE) {
        diagnostic = Format("write refused: tank=%s error=%u", tank.id.c_str(), static_cast<unsigned int>(error));
        return WriteResult::Refused;
    }
    if (!ReadVar(tank.quantityVar, g_gallonsUnit, tank.index, readBack, tank.id.c_str(), diagnostic)) return WriteResult::NotConfirmed;
    if (std::abs(readBack - gallons) <= 0.01) return WriteResult::Confirmed;
    diagnostic = Format("read-back differed: tank=%s writtenGal=%.4f readBackGal=%.4f unusableGal=%.4f", tank.id.c_str(), gallons, readBack, tank.unusableGallons);
    return WriteResult::NotConfirmed;
}

bool IsFuelUnlimited() {
    double unlimited = 0;
    std::string diagnostic;
    return ReadVar(g_unlimitedFuel, g_boolUnit, 0, unlimited, "UNLIMITED FUEL", diagnostic) && unlimited >= 0.5;
}

// ---- Fuel state

TankLayout LayoutOf(const FuelState& state) {
    TankLayout layout;
    for (const auto& tank : state.tanks) layout.emplace_back(tank.id, tank.capacityGallons);
    return layout;
}

bool SameLayout(const TankLayout& left, const TankLayout& right) {
    return left.size() == right.size() && std::equal(left.begin(), left.end(), right.begin(), [](const auto& a, const auto& b) {
        return a.first == b.first && std::abs(a.second - b.second) <= 0.01;
    });
}

bool AddTank(FuelState& state, Tank tank, std::string& diagnostic) {
    if (tank.quantityGallons < -0.05 || tank.quantityGallons > tank.capacityGallons * 1.05 + 1) {
        diagnostic = Format("invalid tank values: tank=%s quantityGal=%.4f capacityGal=%.4f", tank.id.c_str(), tank.quantityGallons, tank.capacityGallons);
        return false;
    }
    // A full tank may hold slightly more than its usable capacity. The real quantity is kept, so that nothing gets lost.
    state.totalKg += tank.quantityGallons * state.kgPerGallon;
    state.capacityKg += tank.capacityGallons * state.kgPerGallon;
    state.tanks.push_back(std::move(tank));
    return true;
}

bool ReadLegacyTanks(FuelState& state, std::string& diagnostic) {
    double totalGallons = 0;
    double totalCapacityGallons = 0;
    if (!ReadVar(g_totalQuantity, g_gallonsUnit, 0, totalGallons, "FUEL TOTAL QUANTITY", diagnostic) ||
        !ReadVar(g_totalCapacity, g_gallonsUnit, 0, totalCapacityGallons, "FUEL TOTAL CAPACITY", diagnostic)) return false;
    std::string firstIssue;
    for (const auto& named : g_namedTanks) {
        double quantity = 0;
        double capacity = 0;
        std::string issue;
        if (!ReadVar(named.capacityVar, g_gallonsUnit, 0, capacity, named.capacityName, issue) ||
            !ReadVar(named.quantityVar, g_gallonsUnit, 0, quantity, named.quantityName, issue)) {
            if (firstIssue.empty()) firstIssue = issue;
            continue;
        }
        if (capacity > kEpsilon && !AddTank(state, { named.id, 0, named.quantityVar, quantity, capacity, 0, named.priority }, diagnostic)) return false;
    }
    // A tank that was not found would otherwise be missing from the transferred amount.
    const double foundGallons = state.totalKg / state.kgPerGallon;
    const double foundCapacityGallons = state.capacityKg / state.kgPerGallon;
    if (!state.tanks.empty() && std::abs(foundCapacityGallons - totalCapacityGallons) <= std::max(0.25, totalCapacityGallons * 0.001) &&
        std::abs(foundGallons - totalGallons) <= std::max(0.25, totalCapacityGallons * 0.001)) return true;
    diagnostic = Format("legacy tanks do not match the aircraft total: tanks=%u quantityGal=%.3f of %.3f capacityGal=%.3f of %.3f firstIssue=%s",
        static_cast<unsigned int>(state.tanks.size()), foundGallons, totalGallons, foundCapacityGallons, totalCapacityGallons,
        firstIssue.empty() ? "none" : firstIssue.c_str());
    return false;
}

bool StandsForSeveralTanks(int selection) { return (selection >= 1 && selection <= 3) || (selection >= 13 && selection <= 18); }

bool ScanModernTanks(FuelState& state, bool singleTanksOnly, std::string& diagnostic) {
    std::string firstIssue;
    int misses = 0;
    for (int index = 1; index <= kMaximumTankIndex && misses < kMaximumTankIndexGap; ++index) {
        if (singleTanksOnly && StandsForSeveralTanks(index)) continue;
        double quantity = 0;
        double capacity = 0;
        std::string issue;
        if (!ReadVar(g_tankCapacity, g_gallonsUnit, index, capacity, "FUELSYSTEM TANK USABLE CAPACITY", issue) || capacity <= kEpsilon) {
            if (firstIssue.empty()) firstIssue = issue;
            ++misses;
            continue;
        }
        misses = 0;
        double wholeCapacity = 0;
        if (!ReadVar(g_tankWholeCapacity, g_gallonsUnit, index, wholeCapacity, "FUELSYSTEM TANK CAPACITY", issue)) wholeCapacity = capacity;
        // A tank that exists but cannot be read must not be left out silently.
        if (!ReadVar(g_tankQuantity, g_gallonsUnit, index, quantity, "FUELSYSTEM TANK QUANTITY", diagnostic) ||
            !AddTank(state, { "tank-" + std::to_string(index), index, g_tankQuantity, quantity, capacity, std::max(0.0, wholeCapacity - capacity), 0 }, diagnostic)) return false;
    }
    if (state.tanks.empty()) diagnostic = firstIssue.empty() ? "no tank has a positive usable capacity" : firstIssue;
    return !state.tanks.empty();
}

bool ReadAllModernTanks(FuelState& state, std::string& diagnostic) {
    const FuelState empty = state;
    if (!ScanModernTanks(state, false, diagnostic)) return false;
    // The plain total leaves out unusable fuel, which the tanks may include. That matters when little fuel is left.
    double usableGallons = 0;
    double allGallons = 0;
    std::string ignored;
    if (!ReadVar(g_totalQuantity, g_gallonsUnit, 0, usableGallons, "FUEL TOTAL QUANTITY", ignored)) usableGallons = 0;
    if (!ReadVar(g_totalQuantityWithUnusable, g_gallonsUnit, 0, allGallons, "FUEL TOTAL QUANTITY EX1", ignored)) allGallons = 0;
    const double totalGallons = std::max(usableGallons, allGallons);
    if (totalGallons <= kEpsilon) return true;
    const auto countsFuelTwice = [&](const FuelState& candidate) { return candidate.totalKg / candidate.kgPerGallon > totalGallons * 1.05 + 5; };
    if (!countsFuelTwice(state)) return true;
    // In older fuel systems the index is a tank selection, and some selections stand for several tanks together.
    FuelState single = empty;
    if (ScanModernTanks(single, true, diagnostic) && !countsFuelTwice(single)) {
        state = std::move(single);
        return true;
    }
    diagnostic = Format("the tanks hold more fuel than the aircraft reports: tanksGal=%.3f totalGal=%.3f", state.totalKg / state.kgPerGallon, totalGallons);
    return false;
}

const NamedTank* FindNamedTank(const char* id) {
    for (const auto& tank : g_namedTanks) if (std::string(tank.id) == id) return &tank;
    return nullptr;
}

/// Some aircraft, such as the FlyByWire A380X, feed each engine from a tiny tank that they control themselves. Those are no storage.
void LeaveOutSupplyTanks(FuelState& state) {
    double largest = 0;
    for (const auto& tank : state.tanks) largest = std::max(largest, tank.capacityGallons);
    const auto isSupplyTank = [largest](const Tank& tank) { return tank.capacityGallons <= kMaximumSupplyTankGallons && tank.capacityGallons < largest * 0.01; };
    for (const auto& tank : state.tanks) {
        if (!isSupplyTank(tank)) continue;
        state.totalKg -= tank.quantityGallons * state.kgPerGallon;
        state.capacityKg -= tank.capacityGallons * state.kgPerGallon;
    }
    state.tanks.erase(std::remove_if(state.tanks.begin(), state.tanks.end(), isSupplyTank), state.tanks.end());
}

bool ReadModernTanks(FuelState& state, std::string& diagnostic) {
    if (!ReadAllModernTanks(state, diagnostic)) return false;
    LeaveOutSupplyTanks(state);
    return true;
}

// The A32NX family has a modern fuel system, but its own refueling works on the named tank variables. Both must show the same tanks.
void RecognizeAirbus(FuelState& state) {
    if (state.system != FuelSystem::Modern || state.tanks.size() != kAirbusTankIds.size()) return;
    // Once matched they stay so: during a transfer the two values may differ for a frame.
    const auto layout = LayoutOf(state);
    const bool matchedBefore = SameLayout(g_airbusLayout, layout);
    for (size_t i = 0; i < kAirbusTankIds.size(); ++i) {
        const auto* named = FindNamedTank(kAirbusTankIds[i]);
        double quantity = 0;
        double capacity = 0;
        std::string diagnostic;
        if (named == nullptr || !ReadVar(named->quantityVar, g_gallonsUnit, 0, quantity, named->quantityName, diagnostic) ||
            !ReadVar(named->capacityVar, g_gallonsUnit, 0, capacity, named->capacityName, diagnostic) ||
            std::abs(capacity - state.tanks[i].capacityGallons) > 0.1 ||
            (!matchedBefore && std::abs(quantity - state.tanks[i].quantityGallons) > 0.1)) return;
    }
    for (size_t i = 0; i < kAirbusPriorities.size(); ++i) state.tanks[i].priority = kAirbusPriorities[i];
    state.isAirbus = true;
    g_airbusLayout = layout;
}

bool ReadFuelSystem(FuelSystem system, FuelState& state, std::string& diagnostic) {
    state = {};
    state.system = system;
    double poundsPerGallon = 0;
    if (!ReadVar(g_fuelWeightPerGallon, g_poundsUnit, 0, poundsPerGallon, "FUEL WEIGHT PER GALLON", diagnostic)) return false;
    if (poundsPerGallon <= 0) {
        diagnostic = "FUEL WEIGHT PER GALLON is not positive";
        return false;
    }
    state.kgPerGallon = poundsPerGallon * kPoundsToKg;
    if (system == FuelSystem::Legacy ? !ReadLegacyTanks(state, diagnostic) : !ReadModernTanks(state, diagnostic)) return false;
    RecognizeAirbus(state);
    return true;
}

bool ReadFuelState(FuelState& state) {
    std::string diagnostic;
    if (g_fuelSystem != FuelSystem::Unknown) {
        if (ReadFuelSystem(g_fuelSystem, state, diagnostic)) {
            g_readFailures = 0;
            g_readDiagnostic = Format("read succeeded: tanks=%u capacityKg=%.2f", static_cast<unsigned int>(state.tanks.size()), state.capacityKg);
            return true;
        }
        g_readDiagnostic = diagnostic;
        // The other system may offer plausible values too, so one failed reading must not switch to it.
        if (g_operationRunning || ++g_readFailures < kMaximumReadFailures) return false;
        g_fuelSystem = FuelSystem::Unknown;
        g_readFailures = 0;
    }
    // NEW FUEL SYSTEM is only the first guess, because some aircraft report the wrong system.
    double modern = 0;
    const bool reportsModern = ReadVar(g_newFuelSystem, g_boolUnit, 0, modern, "NEW FUEL SYSTEM", diagnostic) && modern >= 0.5;
    const auto first = reportsModern ? FuelSystem::Modern : FuelSystem::Legacy;
    const auto second = reportsModern ? FuelSystem::Legacy : FuelSystem::Modern;
    std::string firstDiagnostic;
    std::string secondDiagnostic;
    if (ReadFuelSystem(first, state, firstDiagnostic)) g_fuelSystem = first;
    else if (ReadFuelSystem(second, state, secondDiagnostic)) g_fuelSystem = second;
    else {
        g_readDiagnostic = firstDiagnostic + "; other fuel system: " + secondDiagnostic;
        return false;
    }
    g_readDiagnostic = Format("read succeeded: tanks=%u capacityKg=%.2f", static_cast<unsigned int>(state.tanks.size()), state.capacityKg);
    return true;
}

/// Writes every tank's current value back to learn whether the aircraft accepts them. Stops at the first tank that does not keep it,
/// and puts back once what that tank has lost or gained.
void ProbeWrites(const FuelState& state) {
    g_probe = {};
    g_probe.layout = LayoutOf(state);
    g_probe.at = SteadyClock::now();
    g_probe.writable = true;
    for (const auto& tank : state.tanks) {
        double readBack = tank.quantityGallons;
        std::string diagnostic;
        const auto result = WriteTank(tank, tank.quantityGallons, readBack, diagnostic);
        const bool confirmed = result == WriteResult::Confirmed;
        if (result == WriteResult::NotConfirmed) {
            g_probe.changedFuel = true;
            Tank corrected = tank;
            corrected.unusableGallons += tank.quantityGallons - readBack;
            double restored = readBack;
            std::string ignored;
            const bool isRestored = WriteTank(corrected, tank.quantityGallons, restored, ignored) == WriteResult::Confirmed;
            diagnostic += Format(" restored=%s", isRestored ? "true" : "false");
        }
        g_probe.writable = g_probe.writable && confirmed;
        g_probe.lines.push_back(Format("tank=%s beforeGal=%.4f readBackGal=%.4f writable=%s detail=%s", tank.id.c_str(), tank.quantityGallons, readBack,
            confirmed ? "true" : "false", diagnostic.empty() ? "none" : diagnostic.c_str()));
        if (confirmed) continue;
        g_probe.reason = diagnostic;
        return;
    }
}

void EnsureProbed(const FuelState& state) {
    if (g_operationRunning) return;
    const bool newLayout = !SameLayout(g_probe.layout, LayoutOf(state));
    if (newLayout) g_native.hadNoEffect = false;
    // A refused write may only mean that the aircraft was still loading.
    if (newLayout || (!g_probe.writable && !g_probe.changedFuel && SecondsSince(g_probe.at) >= kWriteProbeRetrySeconds)) ProbeWrites(state);
}

// ---- A32NX family

bool HasAirbusRefuelController(const FuelState& state) {
    if (!state.isAirbus || fsVarsGetLVarId("A32NX_REFUEL_STARTED_BY_USR") == FS_VAR_INVALID_ID ||
        fsVarsGetLVarId("A32NX_EFB_REFUEL_RATE_SETTING") == FS_VAR_INVALID_ID) return false;
    return std::all_of(kAirbusTargetVars.begin(), kAirbusTargetVars.end(), [](const char* name) { return fsVarsGetLVarId(name) != FS_VAR_INVALID_ID; });
}

/// Ends the aircraft's refueling and gives the crew's own refuel rate back. A failure is retried from the frame update.
bool EndNativeRefuel() {
    if (!g_native.borrowed) return true;
    const bool stopped = fsVarsLVarSet(g_native.started, g_boolUnit, 0) == FS_VAR_ERROR_NONE;
    const bool restored = fsVarsLVarSet(g_native.rate, g_numberUnit, g_native.crewRate) == FS_VAR_ERROR_NONE;
    g_native.sinceRestoreSeconds = 0;
    if ((stopped && restored) || ++g_native.restoreAttempts >= kNativeRestoreAttempts) g_native.borrowed = false;
    if (!stopped || !restored) Log(Format("Restoring the A32NX refuel settings failed, attempt %d.", g_native.restoreAttempts));
    return stopped && restored;
}

/// Takes over the refueling of the aircraft. The first targets start it.
bool BorrowNativeRefuel(std::string& error) {
    // The stored rate of an unfinished refueling is the crew's own; reading it now would store the instant rate instead.
    if (!EndNativeRefuel()) {
        error = "could not end the previous A32NX refueling";
        return false;
    }
    g_native.started = fsVarsGetLVarId("A32NX_REFUEL_STARTED_BY_USR");
    g_native.rate = fsVarsGetLVarId("A32NX_EFB_REFUEL_RATE_SETTING");
    for (size_t i = 0; i < kAirbusTargetVars.size(); ++i) g_native.targets[i] = fsVarsGetLVarId(kAirbusTargetVars[i]);
    double crewRate = 0;
    if (g_boolUnit < 0 || g_numberUnit < 0 || fsVarsLVarGet(g_native.rate, g_numberUnit, &crewRate) != FS_VAR_ERROR_NONE || !std::isfinite(crewRate)) {
        error = "could not read the A32NX refuel settings";
        return false;
    }
    g_native.borrowed = true;
    g_native.crewRate = crewRate;
    g_native.restoreAttempts = 0;
    return true;
}

/// The aircraft ends its refueling whenever the targets are reached, so every step starts it again.
bool SetNativeTargets(const std::vector<double>& gallons) {
    bool accepted = gallons.size() == g_native.targets.size();
    for (size_t i = 0; accepted && i < gallons.size(); ++i) accepted = fsVarsLVarSet(g_native.targets[i], g_numberUnit, gallons[i]) == FS_VAR_ERROR_NONE;
    return accepted && fsVarsLVarSet(g_native.rate, g_numberUnit, kNativeInstantRate) == FS_VAR_ERROR_NONE &&
        fsVarsLVarSet(g_native.started, g_boolUnit, 1) == FS_VAR_ERROR_NONE;
}

// ---- Operations

/// The methods this aircraft supports, best first.
std::vector<std::string> WriteMethods(const FuelState& state, std::string& reason) {
    std::vector<std::string> methods;
    if (IsFuelUnlimited()) {
        reason = "unlimited fuel is switched on in the simulator, so fuel cannot be transferred";
        return methods;
    }
    const bool native = HasAirbusRefuelController(state);
    // The A32NX family reverts direct writes at once, so its own controller is the only choice. Its variables can also be left
    // over from an earlier flight with such an aircraft; then the controller does nothing and the other methods come first.
    if (native && !g_native.hadNoEffect) return { "a32nx-native" };
    if (g_probe.writable) methods.emplace_back(state.system == FuelSystem::Legacy ? "legacy" : "modern");
    if (native) methods.emplace_back("a32nx-native");
    if (methods.empty()) reason = g_probe.reason.empty() ? "the aircraft did not accept the fuel write probe" : g_probe.reason;
    return methods;
}

/// Uses the order that VTSD read from flight_model.cfg, but only when it names every tank.
void ApplyPriorities(FuelState& state, const TankPriorities& priorities) {
    std::vector<int> found;
    for (const auto& tank : state.tanks)
        for (const auto& item : priorities)
            if (item.first == tank.id) {
                found.push_back(item.second);
                break;
            }
    if (found.size() != state.tanks.size()) return;
    for (size_t i = 0; i < found.size(); ++i) state.tanks[i].priority = found[i];
}

/// Fills the tanks with the highest priority first and empties those with the lowest first. Tanks with the same priority share
/// the fuel by free space or content. Returns false at the full or empty boundary.
bool DistributeFuel(const FuelState& state, double deltaKg, std::vector<double>& targetGallons) {
    targetGallons.clear();
    std::vector<int> order;
    for (const auto& tank : state.tanks) {
        targetGallons.push_back(tank.quantityGallons);
        order.push_back(tank.priority);
    }
    std::sort(order.begin(), order.end());
    order.erase(std::unique(order.begin(), order.end()), order.end());
    if (deltaKg > 0) std::reverse(order.begin(), order.end());
    const auto roomOf = [deltaKg](const Tank& tank) { return std::max(0.0, deltaKg > 0 ? tank.capacityGallons - tank.quantityGallons : tank.quantityGallons); };
    double left = std::abs(deltaKg) / state.kgPerGallon;
    bool changed = false;
    for (const int priority : order) {
        double room = 0;
        for (const auto& tank : state.tanks) if (tank.priority == priority) room += roomOf(tank);
        if (room <= kEpsilon || left <= 0) continue;
        const double share = std::min(1.0, left / room);
        for (size_t i = 0; i < state.tanks.size(); ++i)
            if (state.tanks[i].priority == priority) targetGallons[i] += (deltaKg > 0 ? 1 : -1) * roomOf(state.tanks[i]) * share;
        left -= room * share;
        changed = true;
    }
    return changed;
}

Operation* FindOperation(const std::string& id) {
    for (auto& operation : g_operations) if (operation.id == id) return &operation;
    return nullptr;
}

Operation* RunningOperation() { return g_operationRunning ? &g_operations.back() : nullptr; }

void EndOperation(Operation& operation, const char* state, const std::string& reason = "") {
    operation.state = state;
    operation.reason = reason;
    g_operationRunning = false;
    if (operation.method == "a32nx-native") EndNativeRefuel();
    Log(Format("Fuel operation ended: id=%s state=%s requestedKg=%.2f writtenKg=%.2f reason=%s", operation.id.c_str(), state,
        operation.requestedKg, operation.writtenKg, reason.empty() ? "none" : reason.c_str()));
}

/// Also called for requests, because the simulator may not run frames, for example while it loads.
void ExpireOperation() {
    if (auto* operation = RunningOperation(); operation != nullptr && SecondsSince(operation->startedAt) >= operation->lifetimeSeconds)
        EndOperation(*operation, "Stopped", "the operation took too long");
}

/// Returns the operation, or nullptr with the reason when nothing was started.
const Operation* StartOperation(const std::string& id, double requestedKg, const std::string& method, double flowSeconds, double lifetimeSeconds,
    const TankPriorities& priorities, std::string& error) {
    if (id.empty() || id.size() > 64 || !std::isfinite(requestedKg) || std::abs(requestedKg) < kEpsilon || !std::isfinite(flowSeconds)) {
        error = "An operation needs an ID, a finite non-zero amount and a duration.";
        return nullptr;
    }
    // A repeated request, for example because the answer was lost, reports the operation instead of writing the fuel again.
    if (const auto* existing = FindOperation(id)) {
        if (std::abs(existing->requestedKg - requestedKg) <= kEpsilon && existing->method == method) return existing;
        error = "The operation ID is already used for another amount or method.";
        return nullptr;
    }
    // The simulator handles requests late when it was busy. VTSD no longer waits for the result of an expired one.
    if (!(lifetimeSeconds > 0)) {
        error = "The request has expired.";
        return nullptr;
    }
    if (g_operationRunning) {
        error = "Another fuel operation is still running.";
        return nullptr;
    }
    FuelState state;
    if (!ReadFuelState(state)) {
        error = g_readDiagnostic;
        return nullptr;
    }
    ApplyPriorities(state, priorities);
    EnsureProbed(state);
    const auto methods = WriteMethods(state, error);
    if (methods.empty()) return nullptr;
    if (std::find(methods.begin(), methods.end(), method) == methods.end()) {
        error = "The current aircraft does not support the write method " + method + ".";
        return nullptr;
    }
    std::vector<double> targets;
    if (!DistributeFuel(state, requestedKg, targets)) {
        error = "Fuel capacity or empty boundary reached.";
        return nullptr;
    }
    if (method == "a32nx-native" && !BorrowNativeRefuel(error)) return nullptr;

    Operation operation;
    operation.id = id;
    operation.method = method;
    operation.layout = LayoutOf(state);
    operation.requestedKg = requestedKg;
    operation.priorities = priorities;
    operation.flowSeconds = std::max(0.0, std::min(flowSeconds, kMaximumFlowSeconds));
    operation.lifetimeSeconds = std::min(lifetimeSeconds, kMaximumOperationLifetimeSeconds);
    operation.startedAt = SteadyClock::now();
    if (g_operations.size() >= kMaximumOperations) g_operations.pop_front();
    g_operations.push_back(std::move(operation));
    g_operationRunning = true;
    Log(Format("Fuel operation started: id=%s method=%s requestedKg=%.2f flowSeconds=%.2f", id.c_str(), method.c_str(), requestedKg, flowSeconds));
    return &g_operations.back();
}

/// Moves the targets of the aircraft's own refueling in steps. Each step waits until the aircraft has reached the previous one.
void AdvanceNative(Operation& operation, const FuelState& state, double seconds) {
    operation.waitedSeconds += seconds;
    if (!operation.nativeTargets.empty()) {
        double missingKg = 0;
        for (size_t i = 0; i < state.tanks.size(); ++i) missingKg += std::abs(operation.nativeTargets[i] - state.tanks[i].quantityGallons) * state.kgPerGallon;
        // The aircraft sets all tanks at once. What is missing after that was burned by the engines.
        if (missingKg > std::abs(operation.nativeStepKg) * 0.5) {
            if (operation.waitedSeconds < kNativeStepTimeoutSeconds) return;
            g_native.hadNoEffect = operation.writtenKg == 0;
            EndOperation(operation, "Stopped", "the A32NX refueling did not reach its target in time");
            return;
        }
        operation.writtenKg += operation.nativeStepKg;
        operation.nativeTargets.clear();
        g_native.hadNoEffect = false;
    }
    const bool lastStep = operation.elapsedSeconds >= operation.flowSeconds;
    const double dueKg = operation.requestedKg * (lastStep ? 1.0 : operation.elapsedSeconds / operation.flowSeconds) - operation.writtenKg;
    std::vector<double> targets;
    const bool due = dueKg * operation.requestedKg > 0 && std::abs(dueKg) / state.kgPerGallon > kEpsilon;
    if (due && DistributeFuel(state, dueKg, targets)) {
        if (!lastStep && (operation.waitedSeconds < kNativeStepSeconds || std::abs(dueKg) < kNativeMinimumStepKg)) return;
        operation.nativeStepKg = 0;
        for (size_t i = 0; i < targets.size(); ++i) operation.nativeStepKg += (targets[i] - state.tanks[i].quantityGallons) * state.kgPerGallon;
        operation.nativeTargets = targets;
        operation.waitedSeconds = 0;
        if (!SetNativeTargets(targets)) EndOperation(operation, "Failed", "the A32NX refueling did not accept the fuel targets");
        return;
    }
    // The engine control must see the new quantities before the refueling ends, or it puts the previous ones back.
    if ((due || lastStep) && operation.waitedSeconds >= kNativeRefuelHoldSeconds)
        EndOperation(operation, "Completed", due ? "fuel capacity or empty boundary reached" : "");
}

void AdvanceFlow(Operation& operation, const FuelState& state) {
    const bool lastStep = operation.elapsedSeconds >= operation.flowSeconds;
    const double dueKg = operation.requestedKg * (lastStep ? 1.0 : operation.elapsedSeconds / operation.flowSeconds) - operation.writtenKg;
    if (dueKg * operation.requestedKg > 0 && std::abs(dueKg) / state.kgPerGallon > kEpsilon) {
        std::vector<double> targets;
        if (!DistributeFuel(state, dueKg, targets)) {
            EndOperation(operation, "Completed", "fuel capacity or empty boundary reached");
            return;
        }
        for (size_t i = 0; i < state.tanks.size(); ++i) {
            const double before = state.tanks[i].quantityGallons;
            // A tank without a share, such as one that is already full, is not touched.
            if (targets[i] == before) continue;
            double readBack = before;
            std::string diagnostic;
            const auto result = WriteTank(state.tanks[i], targets[i], readBack, diagnostic);
            if (result == WriteResult::Refused) {
                EndOperation(operation, "Failed", diagnostic);
                return;
            }
            // Some aircraft show a write only in the next frame. VTSD measures afterwards what the aircraft really kept.
            operation.writtenKg += ((result == WriteResult::Confirmed ? readBack : targets[i]) - before) * state.kgPerGallon;
        }
    }
    if (lastStep) EndOperation(operation, "Completed");
}

void AdvanceFuel(double seconds) {
    if (!std::isfinite(seconds) || seconds <= 0) return;
    ExpireOperation();
    auto* operation = RunningOperation();
    if (operation == nullptr) {
        g_native.sinceRestoreSeconds += seconds;
        if (g_native.borrowed && g_native.sinceRestoreSeconds >= kNativeRestoreRetrySeconds) EndNativeRefuel();
        return;
    }
    operation->elapsedSeconds += seconds;
    operation->sinceStepSeconds += seconds;
    if (operation->sinceStepSeconds < kFlowStepSeconds && operation->elapsedSeconds < operation->flowSeconds) return;
    const double stepSeconds = operation->sinceStepSeconds;
    operation->sinceStepSeconds = 0;

    FuelState state;
    if (!ReadFuelState(state)) {
        if (++operation->readFailures >= kMaximumReadFailures) EndOperation(*operation, "Failed", g_readDiagnostic);
        return;
    }
    operation->readFailures = 0;
    ApplyPriorities(state, operation->priorities);
    if (!SameLayout(operation->layout, LayoutOf(state))) EndOperation(*operation, "Stopped", "the aircraft or its tanks changed");
    else if (IsFuelUnlimited()) EndOperation(*operation, "Stopped", "unlimited fuel was switched on");
    else if (operation->method == "a32nx-native") AdvanceNative(*operation, state, stepSeconds);
    else AdvanceFlow(*operation, state);
}

// ---- Requests

rapidjson::Value Text(const std::string& value, JsonAllocator& allocator) {
    return rapidjson::Value(value.c_str(), static_cast<rapidjson::SizeType>(value.size()), allocator);
}

rapidjson::Value TextList(const std::vector<std::string>& values, JsonAllocator& allocator) {
    rapidjson::Value list(rapidjson::kArrayType);
    for (const auto& value : values) list.PushBack(Text(value, allocator), allocator);
    return list;
}

std::string ReadString(const rapidjson::Document& request, const char* name) {
    const auto member = request.FindMember(name);
    return member != request.MemberEnd() && member->value.IsString() ? std::string(member->value.GetString(), member->value.GetStringLength()) : std::string();
}

double ReadNumber(const rapidjson::Document& request, const char* name) {
    const auto member = request.FindMember(name);
    return member != request.MemberEnd() && member->value.IsNumber() ? member->value.GetDouble() : std::nan("");
}

void AddFuelState(rapidjson::Document& response, const FuelState& state) {
    auto& allocator = response.GetAllocator();
    rapidjson::Value fuel(rapidjson::kObjectType);
    fuel.AddMember("sampledAtUtc", Text(TimestampUtc(), allocator), allocator);
    fuel.AddMember("currentFuelKg", std::max(0.0, state.totalKg), allocator);
    fuel.AddMember("capacityKg", std::max(state.capacityKg, state.totalKg), allocator);
    fuel.AddMember("fuelWeightPerGallonLb", state.kgPerGallon / kPoundsToKg, allocator);
    rapidjson::Value tanks(rapidjson::kArrayType);
    for (const auto& tank : state.tanks) {
        rapidjson::Value item(rapidjson::kObjectType);
        item.AddMember("tankId", Text(tank.id, allocator), allocator);
        item.AddMember("currentKg", std::max(0.0, tank.quantityGallons) * state.kgPerGallon, allocator);
        item.AddMember("capacityKg", std::max(tank.capacityGallons, tank.quantityGallons) * state.kgPerGallon, allocator);
        tanks.PushBack(item, allocator);
    }
    fuel.AddMember("tanks", tanks, allocator);
    response.AddMember("fuelState", fuel, allocator);
}

void AddOperation(rapidjson::Document& response, const Operation& operation) {
    auto& allocator = response.GetAllocator();
    rapidjson::Value item(rapidjson::kObjectType);
    item.AddMember("operationId", Text(operation.id, allocator), allocator);
    item.AddMember("state", Text(operation.state, allocator), allocator);
    item.AddMember("writtenKg", operation.writtenKg, allocator);
    if (!operation.reason.empty()) item.AddMember("reason", Text(operation.reason, allocator), allocator);
    response.AddMember("operation", item, allocator);
}

void AddDiagnostics(rapidjson::Document& response, const std::vector<std::string>& methods, const std::string& readOnlyReason, bool withProbe) {
    auto& allocator = response.GetAllocator();
    rapidjson::Value diagnostics(rapidjson::kObjectType);
    diagnostics.AddMember("fuelReadDiagnostic", Text(g_readDiagnostic, allocator), allocator);
    diagnostics.AddMember("fuelReadOnlyReason", Text(readOnlyReason, allocator), allocator);
    diagnostics.AddMember("writeMethods", TextList(methods, allocator), allocator);
    if (withProbe) diagnostics.AddMember("writeProbe", TextList(g_probe.lines, allocator), allocator);
    response.AddMember("diagnostics", diagnostics, allocator);
}

/// Fills in the answer and returns the error, which is empty when the request succeeded.
std::string HandleRequest(const rapidjson::Document& request, const std::string& action, rapidjson::Document& response) {
    auto& allocator = response.GetAllocator();
    if (action == "HELLO") return "";
    const auto version = request.FindMember("protocolVersion");
    if (version == request.MemberEnd() || !version->value.IsInt() || version->value.GetInt() != kProtocolVersion) return "Bridge protocol version mismatch.";
    ExpireOperation();

    if (action == "GET_CAPABILITIES") {
        FuelState state;
        std::vector<std::string> capabilities;
        std::vector<std::string> methods;
        std::string reason;
        // VTSD asks after it connects and after another aircraft was loaded, so nothing learned earlier is kept.
        if (!g_operationRunning) {
            g_fuelSystem = FuelSystem::Unknown;
            g_readFailures = 0;
            g_airbusLayout.clear();
            g_native.hadNoEffect = false;
        }
        if (ReadFuelState(state)) {
            capabilities.emplace_back("fuel.read");
            if (!g_operationRunning) ProbeWrites(state);
            methods = WriteMethods(state, reason);
            if (!methods.empty()) capabilities.emplace_back("fuel.write");
        }
        else reason = g_readDiagnostic;
        response.AddMember("capabilities", TextList(capabilities, allocator), allocator);
        AddDiagnostics(response, methods, reason, true);
        return "";
    }
    if (action == "GET_FUEL_STATE") {
        FuelState state;
        if (!ReadFuelState(state)) return g_readDiagnostic;
        EnsureProbed(state);
        std::string reason;
        const auto methods = WriteMethods(state, reason);
        AddFuelState(response, state);
        AddDiagnostics(response, methods, reason, false);
        return "";
    }
    if (action == "APPLY_FUEL_DELTA") {
        std::string error;
        TankPriorities priorities;
        const auto member = request.FindMember("tankPriorities");
        if (member != request.MemberEnd() && member->value.IsObject())
            for (const auto& item : member->value.GetObject())
                if (item.value.IsInt()) priorities.emplace_back(std::string(item.name.GetString(), item.name.GetStringLength()), item.value.GetInt());
        const auto* operation = StartOperation(ReadString(request, "operationId"), ReadNumber(request, "deltaKg"), ReadString(request, "writeMethod"),
            ReadNumber(request, "durationMs") / 1000, (ReadNumber(request, "expiresAtUnixMs") - UnixMilliseconds()) / 1000, priorities, error);
        if (operation != nullptr) AddOperation(response, *operation);
        return error;
    }
    if (action == "GET_OPERATION") {
        Operation unknown;
        unknown.id = ReadString(request, "operationId");
        unknown.state = "Unknown";
        const auto* operation = FindOperation(unknown.id);
        AddOperation(response, operation != nullptr ? *operation : unknown);
        return "";
    }
    return "Unsupported bridge action.";
}

void OnRequest(const char* bytes, unsigned int size, void*) {
    if (bytes == nullptr || size > 8192) return;
    while (size > 0 && bytes[size - 1] == '\0') --size;
    rapidjson::Document request;
    // Iterative, because deeply nested input would exhaust the small stack of a WASM module.
    request.Parse<rapidjson::kParseIterativeFlag>(bytes, size);
    if (request.HasParseError() || !request.IsObject()) return;
    const auto requestId = ReadString(request, "requestId");
    const auto action = ReadString(request, "action");
    if (requestId.empty() || requestId.size() > 64 || action.empty() || action.size() > 64) return;

    rapidjson::Document response(rapidjson::kObjectType);
    auto& allocator = response.GetAllocator();
    response.AddMember("requestId", Text(requestId, allocator), allocator);
    response.AddMember("action", Text(action, allocator), allocator);
    response.AddMember("protocolVersion", kProtocolVersion, allocator);
    response.AddMember("bridgeVersion", Text(kBridgeVersion, allocator), allocator);
    const auto error = HandleRequest(request, action, response);
    response.AddMember("status", Text(error.empty() ? "Success" : "Failed", allocator), allocator);
    if (!error.empty()) {
        response.AddMember("error", Text(error, allocator), allocator);
        Log(action + " failed: " + error);
    }
    rapidjson::StringBuffer buffer;
    rapidjson::Writer<rapidjson::StringBuffer> writer(buffer);
    response.Accept(writer);
    const bool sent = fsCommBusCall(kResponseEvent, buffer.GetString(), static_cast<unsigned int>(buffer.GetSize() + 1), FsCommBusBroadcast_SimConnect);
    if (!sent || action == "HELLO") Log(action + (sent ? " answered." : " could not be answered."));
}

} // namespace

extern "C" MSFS_CALLBACK void module_init(void) {
    g_newFuelSystem = fsVarsGetAVarId("NEW FUEL SYSTEM");
    g_unlimitedFuel = fsVarsGetAVarId("UNLIMITED FUEL");
    g_tankQuantity = fsVarsGetAVarId("FUELSYSTEM TANK QUANTITY");
    g_tankCapacity = fsVarsGetAVarId("FUELSYSTEM TANK USABLE CAPACITY");
    g_tankWholeCapacity = fsVarsGetAVarId("FUELSYSTEM TANK CAPACITY");
    g_fuelWeightPerGallon = fsVarsGetAVarId("FUEL WEIGHT PER GALLON");
    g_totalQuantity = fsVarsGetAVarId("FUEL TOTAL QUANTITY");
    g_totalQuantityWithUnusable = fsVarsGetAVarId("FUEL TOTAL QUANTITY EX1");
    g_totalCapacity = fsVarsGetAVarId("FUEL TOTAL CAPACITY");
    for (auto& tank : g_namedTanks) {
        tank.quantityVar = fsVarsGetAVarId(tank.quantityName);
        tank.capacityVar = fsVarsGetAVarId(tank.capacityName);
    }
    g_boolUnit = fsVarsGetUnitId("Bool");
    g_numberUnit = fsVarsGetUnitId("Number");
    g_gallonsUnit = fsVarsGetUnitId("Gallons");
    g_poundsUnit = fsVarsGetUnitId("Pounds");
    g_registered = fsCommBusRegister(kRequestEvent, OnRequest, nullptr);
    Log(g_registered ? "Request listener registered." : "Request listener registration FAILED.");
}

extern "C" MSFS_CALLBACK void module_post_sim_systems_update(float dTime) { AdvanceFuel(static_cast<double>(dTime)); }

extern "C" MSFS_CALLBACK void module_deinit(void) {
    EndNativeRefuel();
    if (g_registered) fsCommBusUnregisterOneEvent(kRequestEvent, OnRequest, nullptr);
    g_registered = false;
}
