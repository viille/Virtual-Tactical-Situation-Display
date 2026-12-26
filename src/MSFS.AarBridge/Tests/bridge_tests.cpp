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

rapidjson::Document Apply(const std::string& id, double kg, const char* method = "auto", int durationMs = 1000) {
    return Send("\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":2,\"operationId\":\"" + id + "\",\"deltaKg\":" + std::to_string(kg) +
        ",\"durationMs\":" + std::to_string(durationMs) + ",\"writeMethod\":\"" + method + "\"");
}

rapidjson::Document Query(const std::string& id) {
    return Send("\"action\":\"GET_OPERATION\",\"protocolVersion\":2,\"operationId\":\"" + id + "\"");
}

std::string StateOf(const rapidjson::Document& document) {
    return document.HasMember("operation") ? document["operation"]["state"].GetString() : "";
}

size_t MethodCount(const rapidjson::Document& document) { return document["diagnostics"]["writeMethods"].Size(); }

void Run(double seconds, double frame = 1.0 / 30) { for (double t = 0; t < seconds; t += frame) module_post_sim_systems_update(static_cast<float>(frame)); }

void Load(const std::map<int, std::pair<double, double>>& modern, bool flag = true) {
    aircraft = {};
    aircraft.modern = modern;
    aircraft.values["NEW FUEL SYSTEM"] = flag ? 1 : 0;
    aircraft.values["FUEL WEIGHT PER GALLON"] = 6.7;
    module_deinit();
    g_operations.clear();
    g_activeOperationId.clear();
    g_fuelSystemKind = FuelSystemKind::Unknown;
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
    Check(std::string(Apply("a", 40)["status"].GetString()) == "Failed", "an ID cannot be reused for another amount");
    Check(StateOf(Query("never-sent")) == "Unknown", "an operation that never arrived is reported as unknown");
}

void TestOnlyOneOperation() {
    Load({ { 1, { 100, 500 } } });
    Apply("a", 30);
    Check(std::string(Apply("b", 30)["status"].GetString()) == "Failed", "a second operation is refused");
    Check(std::string(Send("\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":1,\"deltaKg\":30")["status"].GetString()) == "Failed",
        "protocol 1 cannot write into a running operation");
    Run(0.5);
    Send("\"action\":\"FINISH_FUEL_OPERATION\",\"protocolVersion\":2");
    const double stopped = ModernTotal();
    Run(2);
    Check(StateOf(Query("a")) == "Stopped" && Near(ModernTotal(), stopped), "a stopped operation writes nothing more");
}

void TestTankGapsAndBoundaries() {
    Load({ { 2, { 100, 110 } }, { 5, { 50, 50 } } });
    const auto state = Send("\"action\":\"GET_FUEL_STATE\",\"protocolVersion\":2");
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
    const auto state = Send("\"action\":\"GET_FUEL_STATE\",\"protocolVersion\":2");
    Check(state.HasMember("fuelState") && Near(state["fuelState"]["currentFuelKg"].GetDouble(), 200 * kGallon), "groups are left out");
}

void TestWrongFuelSystemFlag() {
    Load({ { 1, { 100, 500 } } }, false);
    const auto state = Send("\"action\":\"GET_CAPABILITIES\",\"protocolVersion\":2");
    Check(MethodCount(state) == 1, "a modern aircraft that reports the old system is writable");
    Load({}, true);
    aircraft.values["FUEL TOTAL QUANTITY"] = aircraft.values["FUEL TANK LEFT MAIN QUANTITY"] = 20;
    aircraft.values["FUEL TOTAL CAPACITY"] = aircraft.values["FUEL TANK LEFT MAIN CAPACITY"] = 50;
    Check(MethodCount(Send("\"action\":\"GET_CAPABILITIES\",\"protocolVersion\":2")) == 1, "a legacy aircraft that reports the new system is writable");
    Check(MethodCount(Send("\"action\":\"GET_FUEL_STATE\",\"protocolVersion\":2")) == 1, "and stays writable in later readings");
}

void TestUnwritableAircraft() {
    Load({ { 1, { 100, 500 } } });
    aircraft.acceptsWrites = false;
    Check(MethodCount(Send("\"action\":\"GET_CAPABILITIES\",\"protocolVersion\":2")) == 0, "a refused write probe offers no method");
    Check(std::string(Apply("a", 30)["status"].GetString()) == "Failed", "and refuses the operation");
    aircraft.acceptsWrites = true;
    g_lastWriteProbe -= std::chrono::seconds(11);
    Check(MethodCount(Send("\"action\":\"GET_FUEL_STATE\",\"protocolVersion\":2")) == 1, "the probe is repeated later");
    aircraft.values["UNLIMITED FUEL"] = 1;
    Check(MethodCount(Send("\"action\":\"GET_FUEL_STATE\",\"protocolVersion\":2")) == 0, "unlimited fuel offers no method");
    Check(std::string(Apply("b", 30)["status"].GetString()) == "Failed", "unlimited fuel refuses the operation");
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

void TestAirbusRateIsRestored() {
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
    aircraft.values["L:A32NX_REFUEL_STARTED_BY_USR"] = 0;
    aircraft.values["L:A32NX_EFB_REFUEL_RATE_SETTING"] = 1;
    auto& rate = aircraft.values["L:A32NX_EFB_REFUEL_RATE_SETTING"];

    Check(StateOf(Apply("a", 50)) == "Running" && rate == 2, "the aircraft controller is started");
    for (int i = 0; i < 5; ++i) aircraft.modern[i + 1].first = aircraft.values[std::string("L:A32NX_FUEL_") + desired[i] + "_DESIRED"];
    Run(0.2);
    Check(StateOf(Query("a")) == "Completed" && rate == 1, "the crew's rate returns after the target is reached");

    for (int i = 0; i < 5; ++i) aircraft.values[std::string("FUEL TANK ") + names5[i] + " QUANTITY"] = aircraft.modern[i + 1].first;
    Apply("b", 50);
    Run(16);
    Check(StateOf(Query("b")) == "Stopped" && rate == 1, "a controller that does nothing is ended in time");

    const std::string v1 = "\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":1,\"writeMethod\":\"a32nx-native\",\"deltaKg\":50";
    Send(v1);
    Send(v1);
    Check(rate == 2, "protocol 1 starts the controller");
    Run(21);
    Check(rate == 1 && aircraft.values["L:A32NX_REFUEL_STARTED_BY_USR"] == 0, "a missing VTSD does not leave the instant rate selected");
}

void TestOlderVtsd() {
    Load({ { 1, { 100, 500 } } });
    const auto hello = Send("\"action\":\"HELLO\",\"protocolVersion\":1");
    Check(hello["protocolVersion"].GetInt() == 1 && hello["maxProtocolVersion"].GetInt() == 2, "HELLO offers both protocols");
    const auto applied = Send("\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":1,\"deltaKg\":30");
    Check(std::string(applied["status"].GetString()) == "Success" && applied["protocolVersion"].GetInt() == 1, "protocol 1 writes at once");
    Check(Near((ModernTotal() - 100) * kGallon, 30), "protocol 1 writes the requested amount");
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
FsVarError fsVarsLVarSet(FsLVarId id, FsUnitId, double value) { aircraft.values[names[static_cast<size_t>(id)]] = value; return FS_VAR_ERROR_NONE; }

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
    TestAirbusRateIsRestored();
    TestOlderVtsd();
    if (failures == 0) std::printf("All bridge tests passed.\n");
    return failures == 0 ? 0 : 1;
}
