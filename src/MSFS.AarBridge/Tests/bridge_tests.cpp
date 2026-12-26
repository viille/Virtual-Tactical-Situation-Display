// Runs the bridge against simulated aircraft, without MSFS. The mock covers only the documented behaviour of the SDK calls,
// so it does not replace the simulator test in docs/msfs-aar-bridge-acceptance.md.
//
//   g++ -std=c++17 -Wall -Wextra -ITests/Mock Tests/bridge_tests.cpp -o bridge_tests && ./bridge_tests
//
// Needs the rapidjson headers (Debian and Ubuntu: rapidjson-dev). Run it in src/MSFS.AarBridge.
#include "../Source/main.cpp"

#include <functional>
#include <map>

namespace {

struct Aircraft {
    std::map<std::string, double> values;       // AVars without an index and LVars
    std::map<int, std::pair<double, double>> modern; // index -> quantity, capacity in gallons
    bool acceptsWrites = true;
    bool readable = true;
    int refusedLVarWrites = 0;
} aircraft;

std::vector<std::string> names{ "" };
FsCommBusCallback bridge = nullptr;
std::string answer;
int failures = 0;

int IdOf(const std::string& name) {
    for (size_t i = 1; i < names.size(); ++i) if (names[i] == name) return static_cast<int>(i);
    names.push_back(name);
    return static_cast<int>(names.size() - 1);
}

void Check(bool condition, const char* what) {
    if (condition) return;
    ++failures;
    std::printf("FAILED: %s\n  last answer: %s\n", what, answer.c_str());
}

double ModernTotal() {
    double total = 0;
    for (const auto& tank : aircraft.modern) total += tank.second.first;
    return total;
}

constexpr double kGallon = 6.7 * 0.45359237;

rapidjson::Document Send(const std::string& body) {
    answer.clear();
    const std::string request = "{\"requestId\":\"r\"," + body + "}";
    bridge(request.c_str(), static_cast<unsigned int>(request.size() + 1), nullptr);
    rapidjson::Document document;
    document.Parse(answer.c_str());
    if (document.HasParseError() || !document.IsObject()) { Check(false, "the bridge answered"); document.SetObject(); }
    return document;
}

rapidjson::Document Apply(const std::string& id, double kg, const char* method = "modern", double validSeconds = 35) {
    return Send("\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":2,\"operationId\":\"" + id + "\",\"deltaKg\":" + std::to_string(kg) +
        ",\"durationMs\":1000,\"expiresAtUnixMs\":" + std::to_string(UnixMilliseconds() + validSeconds * 1000) + ",\"writeMethod\":\"" + method + "\"");
}

rapidjson::Document Query(const std::string& id) {
    return Send("\"action\":\"GET_OPERATION\",\"protocolVersion\":2,\"operationId\":\"" + id + "\"");
}

std::string StateOf(const rapidjson::Document& document) {
    return document.HasMember("operation") ? document["operation"]["state"].GetString() : "";
}

rapidjson::Document Capabilities() { return Send("\"action\":\"GET_CAPABILITIES\",\"protocolVersion\":2"); }
rapidjson::Document Fuel() { return Send("\"action\":\"GET_FUEL_STATE\",\"protocolVersion\":2"); }
bool Failed(const rapidjson::Document& document) { return std::string(document["status"].GetString()) == "Failed"; }
std::string FirstMethod(const rapidjson::Document& document) { return document["diagnostics"]["writeMethods"][0].GetString(); }

size_t MethodCount(const rapidjson::Document& document) { return document["diagnostics"]["writeMethods"].Size(); }

void Run(double seconds, double frame = 1.0 / 30) { for (double t = 0; t < seconds; t += frame) module_post_sim_systems_update(static_cast<float>(frame)); }

void Load(const std::map<int, std::pair<double, double>>& modern, bool flag = true) {
    aircraft = {};
    aircraft.modern = modern;
    aircraft.values["NEW FUEL SYSTEM"] = flag ? 1 : 0;
    aircraft.values["FUEL WEIGHT PER GALLON"] = 6.7;
    module_deinit();
    g_operations.clear();
    g_operationRunning = false;
    g_fuelSystem = FuelSystem::Unknown;
    g_readFailures = 0;
    g_probe = {};
    g_native = {};
    g_aliasLayout.clear();
    module_init();
}

bool Near(double left, double right, double tolerance = 0.02) { return std::abs(left - right) <= tolerance; }

void TestSmoothFlow() {
    Load({ { 1, { 100, 500 } }, { 2, { 200, 500 } } });
    const double before = ModernTotal();
    Check(StateOf(Apply("a", 60)) == "Running", "an operation starts");
    Check(Near(ModernTotal(), before), "nothing is written before the first frame");
    Run(0.5);
    const double half = (ModernTotal() - before) * kGallon;
    Check(half > 24 && half < 36, "half of the fuel has flowed after half of the time");
    Run(0.6);
    Check(Near((ModernTotal() - before) * kGallon, 60), "the whole portion is written");
    const auto result = Query("a");
    Check(StateOf(result) == "Completed" && Near(result["operation"]["writtenKg"].GetDouble(), 60), "the result is available afterwards");
    Run(5);
    Check(Near((ModernTotal() - before) * kGallon, 60), "a finished operation writes nothing more");
    Apply("tanker", -60);
    Run(1.1);
    Check(Near(ModernTotal(), before), "defueling removes the same amount");
}

void TestRepeatedRequestWritesOnce() {
    Load({ { 1, { 100, 500 } } });
    Apply("a", 30);
    Check(StateOf(Apply("a", 30)) == "Running", "a repeated request reports the running operation");
    Run(1.1);
    Check(StateOf(Apply("a", 30)) == "Completed", "a repeated request reports the finished operation");
    Run(2);
    Check(Near((ModernTotal() - 100) * kGallon, 30), "a repeated request does not write again");
    Check(Failed(Apply("a", 40)), "an ID cannot be reused for another amount");
    Check(StateOf(Query("never-sent")) == "Unknown", "an operation that never arrived is reported as unknown");
}

void TestOnlyOneOperation() {
    Load({ { 1, { 100, 500 } } });
    Apply("a", 30);
    Check(Failed(Apply("b", 30)), "a second operation is refused");
    Run(2);
    Check(Near((ModernTotal() - 100) * kGallon, 30), "and writes nothing");
}

void TestLateRequestsAndResults() {
    Load({ { 1, { 100, 500 } } });
    Check(Failed(Apply("late", 30, "modern", -1)), "an expired request is refused");
    Check(Failed(Send("\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":2,\"operationId\":\"x\",\"deltaKg\":30,\"durationMs\":1000,\"writeMethod\":\"modern\"")),
        "a request without an expiry time is refused");
    Apply("a", 30);
    Run(0.5);
    g_operations.back().startedAt -= std::chrono::seconds(36);
    const double before = ModernTotal();
    Check(StateOf(Query("a")) == "Stopped", "an operation ends in time even when the simulator runs no frames");
    Run(2);
    Check(Near(ModernTotal(), before), "and writes nothing afterwards");
    Check(StateOf(Apply("a", 30, "modern", -1)) == "Stopped", "its result stays available");
}

void TestShortReadFailures() {
    Load({ { 1, { 100, 500 } } });
    // Values of the other fuel system that look plausible, as some aircraft have them.
    aircraft.values["FUEL TOTAL CAPACITY"] = aircraft.values["FUEL TANK LEFT MAIN CAPACITY"] = 50;
    Capabilities();
    Apply("a", 30);
    Run(0.3);
    aircraft.readable = false;
    Run(0.15);
    Check(Failed(Fuel()), "a missing value is an error, not another fuel system");
    aircraft.readable = true;
    Run(1);
    Check(StateOf(Query("a")) == "Completed" && Near((ModernTotal() - 100) * kGallon, 30), "a short read failure does not end the operation");
    Check(MethodCount(Fuel()) == 1 && FirstMethod(Fuel()) == "modern", "and the aircraft stays writable");
    Apply("b", 30);
    aircraft.readable = false;
    Run(1);
    Check(StateOf(Query("b")) == "Failed", "a lasting read failure ends it");
}

void TestUnusableFuel() {
    Load({ { 1, { 10, 100 } }, { 2, { 10, 100 } } });
    aircraft.values["FUEL TOTAL QUANTITY"] = 5;
    aircraft.values["FUEL TOTAL QUANTITY EX1"] = 20;
    Check(!Failed(Fuel()), "an aircraft with little usable fuel is readable");
    Load({ { 1, { 101, 100 } }, { 2, { 50, 100 } } });
    const auto state = Fuel();
    Check(!Failed(state) && Near(state["fuelState"]["currentFuelKg"].GetDouble(), 151 * kGallon), "a tank slightly above its usable capacity is accepted");
    Apply("a", 20 * kGallon);
    Run(1.1);
    Check(Near(aircraft.modern[1].first, 101) && Near(aircraft.modern[2].first, 70), "and is left as it is");
}

void TestMalformedRequests() {
    Load({ { 1, { 100, 500 } } });
    answer.clear();
    const std::string nested(8000, '[');
    bridge(nested.c_str(), static_cast<unsigned int>(nested.size()), nullptr);
    bridge(nullptr, 0, nullptr);
    bridge("[]", 2, nullptr);
    Check(answer.empty(), "malformed requests are ignored");
    Check(Failed(Send("\"action\":\"GET_FUEL_STATE\"")), "a request without a protocol version is refused");
    Check(Failed(Send("\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":1,\"deltaKg\":30")), "protocol 1 is refused");
    Check(Send("\"action\":\"HELLO\"")["protocolVersion"].GetInt() == 2, "HELLO names the protocol to any VTSD");
}

void TestTankGapsAndBoundaries() {
    Load({ { 2, { 100, 110 } }, { 5, { 50, 50 } } });
    const auto state = Fuel();
    Check(state["fuelState"]["tanks"].Size() == 2, "tanks after an index gap are found");
    Apply("a", 100);
    Run(1.1);
    Check(Near(aircraft.modern[2].first, 110) && Near(aircraft.modern[5].first, 50), "filling stops at capacity and keeps full tanks");
    Check(StateOf(Query("a")) == "Completed" && Near(Query("a")["operation"]["writtenKg"].GetDouble(), 10 * kGallon), "the result names the smaller amount");
}

void TestGroupSelectionsAreNotCountedTwice() {
    // Index 1 is "all tanks", 2 and 3 are the sides; 19 and 20 are the real main tanks.
    Load({ { 1, { 200, 400 } }, { 2, { 100, 200 } }, { 3, { 100, 200 } }, { 19, { 100, 200 } }, { 20, { 100, 200 } } });
    aircraft.values["FUEL TOTAL QUANTITY"] = 200;
    const auto state = Fuel();
    Check(state.HasMember("fuelState") && Near(state["fuelState"]["currentFuelKg"].GetDouble(), 200 * kGallon), "groups are left out");
}

void TestWrongFuelSystemFlag() {
    Load({ { 1, { 100, 500 } } }, false);
    const auto state = Capabilities();
    Check(MethodCount(state) == 1, "a modern aircraft that reports the old system is writable");
    Load({}, true);
    aircraft.values["FUEL TOTAL QUANTITY"] = aircraft.values["FUEL TANK LEFT MAIN QUANTITY"] = 20;
    aircraft.values["FUEL TOTAL CAPACITY"] = aircraft.values["FUEL TANK LEFT MAIN CAPACITY"] = 50;
    Check(MethodCount(Capabilities()) == 1, "a legacy aircraft that reports the new system is writable");
    Check(MethodCount(Fuel()) == 1, "and stays writable in later readings");
}

void TestUnwritableAircraft() {
    Load({ { 1, { 100, 500 } } });
    aircraft.acceptsWrites = false;
    Check(MethodCount(Capabilities()) == 0, "a refused write probe offers no method");
    Check(Failed(Apply("a", 30)), "and refuses the operation");
    aircraft.acceptsWrites = true;
    g_probe.at -= std::chrono::seconds(11);
    Check(MethodCount(Fuel()) == 1, "the probe is repeated later");
    aircraft.values["UNLIMITED FUEL"] = 1;
    Check(MethodCount(Fuel()) == 0, "unlimited fuel offers no method");
    Check(Failed(Apply("b", 30)), "unlimited fuel refuses the operation");
}

void TestAircraftChangeStopsTheFlow() {
    Load({ { 1, { 100, 500 } } });
    Apply("a", 30);
    Run(0.3);
    aircraft.modern = { { 1, { 100, 300 } }, { 2, { 10, 300 } } };
    const double before = ModernTotal();
    Run(2);
    Check(StateOf(Query("a")) == "Stopped" && Near(ModernTotal(), before), "another aircraft is not written");
}

void TestAirbusController() {
    std::map<int, std::pair<double, double>> tanks;
    static constexpr const char* names5[] = { "CENTER", "LEFT MAIN", "RIGHT MAIN", "LEFT AUX", "RIGHT AUX" };
    static constexpr const char* desired[] = { "CENTER", "LEFT_MAIN", "RIGHT_MAIN", "LEFT_AUX", "RIGHT_AUX" };
    for (int i = 1; i <= 5; ++i) tanks[i] = { 100, 500 };
    Load(tanks);
    for (int i = 0; i < 5; ++i) {
        aircraft.values[std::string("FUEL TANK ") + names5[i] + " QUANTITY"] = 100;
        aircraft.values[std::string("FUEL TANK ") + names5[i] + " CAPACITY"] = 500;
        aircraft.values[std::string("L:A32NX_FUEL_") + desired[i] + "_DESIRED"] = 100;
    }
    auto& started = aircraft.values["L:A32NX_REFUEL_STARTED_BY_USR"] = 0;
    auto& rate = aircraft.values["L:A32NX_EFB_REFUEL_RATE_SETTING"] = 1;
    const auto reach = [&](double share) {
        for (int i = 0; i < 5; ++i) {
            auto& quantity = aircraft.modern[i + 1].first;
            quantity += (aircraft.values[std::string("L:A32NX_FUEL_") + desired[i] + "_DESIRED"] - quantity) * share;
        }
    };

    const auto capabilities = Capabilities();
    Check(MethodCount(capabilities) == 1 && FirstMethod(capabilities) == "a32nx-native", "the aircraft controller is the only method");
    Check(StateOf(Apply("a", 50, "a32nx-native")) == "Running" && rate == 2, "the aircraft controller is started");
    reach(0.98);
    Run(0.2);
    Check(StateOf(Query("a")) == "Running", "a target that is almost reached is not the end");
    Check(FirstMethod(Fuel()) == "a32nx-native", "a lagging named variable does not change the method");
    reach(1);
    Run(0.3);
    Check(StateOf(Query("a")) == "Running" && started == 1 && rate == 2, "the controller stays on until the aircraft has taken the new quantities");
    aircraft.refusedLVarWrites = 2;
    Run(0.5);
    Check(StateOf(Query("a")) == "Completed" && rate == 2, "the operation completes although the rate could not be restored");
    Run(1.2);
    Check(rate == 1 && started == 0, "the crew's rate is restored with the next attempt");

    Apply("burn", 50, "a32nx-native");
    reach(0.9);
    Run(1.5);
    Check(StateOf(Query("burn")) == "Completed" && rate == 1, "a controller that has stopped moving fuel is finished");

    Apply("b", 50, "a32nx-native");
    Run(16);
    Check(StateOf(Query("b")) == "Stopped" && rate == 1, "a controller that does nothing is ended in time");
    const auto state = Fuel();
    Check(MethodCount(state) == 3 && FirstMethod(state) == "aliases", "and the confirmed methods are offered first");
    for (int i = 0; i < 5; ++i) aircraft.values[std::string("FUEL TANK ") + names5[i] + " QUANTITY"] = aircraft.modern[i + 1].first;
    Check(FirstMethod(Capabilities()) == "a32nx-native", "until the aircraft is checked again");

    Apply("c", 50, "a32nx-native");
    module_deinit();
    Check(rate == 1 && started == 0, "unloading the bridge restores the crew's rate");
}

} // namespace

FsAVarId fsVarsGetAVarId(const char* name) { return IdOf(name); }
FsLVarId fsVarsGetLVarId(const char* name) {
    const auto key = std::string("L:") + name;
    return aircraft.values.count(key) != 0 ? IdOf(key) : FS_VAR_INVALID_ID;
}
FsUnitId fsVarsGetUnitId(const char*) { return 0; }

FsVarError fsVarsAVarGet(FsAVarId id, FsUnitId, FsVarParamArray params, double* value, FsObjectId) {
    const auto& name = names[static_cast<size_t>(id)];
    if (params.size == 0) {
        const auto found = aircraft.values.find(name);
        *value = found == aircraft.values.end() ? 0 : found->second;
        return FS_VAR_ERROR_NONE;
    }
    if (!aircraft.readable) return FS_VAR_ERROR_FAIL;
    const auto tank = aircraft.modern.find(static_cast<int>(params.index));
    *value = tank == aircraft.modern.end() ? 0 : name == "FUELSYSTEM TANK QUANTITY" ? tank->second.first : tank->second.second;
    return FS_VAR_ERROR_NONE;
}

FsVarError fsVarsAVarSet(FsAVarId id, FsUnitId, FsVarParamArray params, double value, FsObjectId) {
    if (!aircraft.acceptsWrites) return FS_VAR_ERROR_FAIL;
    if (params.size == 0) aircraft.values[names[static_cast<size_t>(id)]] = value;
    else aircraft.modern.at(static_cast<int>(params.index)).first = value;
    return FS_VAR_ERROR_NONE;
}

FsVarError fsVarsLVarGet(FsLVarId id, FsUnitId, double* value) { *value = aircraft.values[names[static_cast<size_t>(id)]]; return FS_VAR_ERROR_NONE; }
FsVarError fsVarsLVarSet(FsLVarId id, FsUnitId, double value) {
    if (aircraft.refusedLVarWrites > 0 && aircraft.refusedLVarWrites-- > 0) return FS_VAR_ERROR_FAIL;
    aircraft.values[names[static_cast<size_t>(id)]] = value;
    return FS_VAR_ERROR_NONE;
}

bool fsCommBusRegister(const char*, FsCommBusCallback callback, void*) { bridge = callback; return true; }
bool fsCommBusUnregisterOneEvent(const char*, FsCommBusCallback, void*) { return true; }
bool fsCommBusCall(const char*, const char* data, unsigned int, FsCommBusBroadcastFlags) { answer = data; return true; }

int main() {
    TestSmoothFlow();
    TestRepeatedRequestWritesOnce();
    TestOnlyOneOperation();
    TestTankGapsAndBoundaries();
    TestGroupSelectionsAreNotCountedTwice();
    TestWrongFuelSystemFlag();
    TestUnwritableAircraft();
    TestAircraftChangeStopsTheFlow();
    TestAirbusController();
    TestLateRequestsAndResults();
    TestShortReadFailures();
    TestUnusableFuel();
    TestMalformedRequests();
    if (failures == 0) std::printf("All bridge tests passed.\n");
    return failures == 0 ? 0 : 1;
}
