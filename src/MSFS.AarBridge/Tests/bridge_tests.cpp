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
    std::map<int, double> unusable; // index -> gallons that a tank holds besides its quantity; a write sets both together
    double lostPerWrite = 0; // an aircraft that does not keep what is written, for a reason the bridge does not know
    bool acceptsWrites = true;
    bool readable = true;
    bool sumsLegacyTanks = false;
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

rapidjson::Document Apply(const std::string& id, double kg, const char* method = "modern", double validSeconds = 35, const std::string& extra = "") {
    return Send("\"action\":\"APPLY_FUEL_DELTA\",\"protocolVersion\":2,\"operationId\":\"" + id + "\",\"deltaKg\":" + std::to_string(kg) +
        ",\"durationMs\":1000,\"expiresAtUnixMs\":" + std::to_string(UnixMilliseconds() + validSeconds * 1000) + ",\"writeMethod\":\"" + method + "\"" + extra);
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
    g_airbusLayout.clear();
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

void TestWritesKeepUnusableFuel() {
    // The default F/A-18 Super Hornet lost five gallons per tank with each probe, and the probe was repeated every ten seconds.
    Load({ { 1, { 100.8564, 300 } }, { 2, { 247.9866, 300 } }, { 3, { 0, 300 } } });
    aircraft.unusable = { { 1, 5 }, { 2, 5 }, { 3, 5 } };
    const double before = ModernTotal();
    for (int i = 0; i < 5; ++i) Check(MethodCount(Capabilities()) == 1, "an aircraft with unusable fuel is writable");
    Check(Near(ModernTotal(), before, 0.001), "and keeps its fuel");
    Apply("fill", 90 * kGallon);
    Run(1.1);
    Check(Near(ModernTotal(), before + 90) && aircraft.modern[3].first > 1, "it receives exactly the portion, also in an empty tank");
    Apply("drain", -90 * kGallon);
    Run(1.1);
    Check(Near(ModernTotal(), before), "and gives exactly the portion");
}

void TestProbeThatChangesFuelIsNotRepeated() {
    for (const double lost : { 5.0, -5.0 }) {
        Load({ { 1, { 100, 500 } }, { 2, { 200, 500 } } });
        aircraft.lostPerWrite = lost;
        Check(MethodCount(Capabilities()) == 0, "a tank that does not keep its quantity offers no method");
        Check(Near(aircraft.modern[1].first, 100) && Near(aircraft.modern[2].first, 200), "its fuel is put back and the other tanks are not touched");
        aircraft.modern[1].first = 90;
        g_probe.at -= std::chrono::seconds(60);
        Fuel();
        Check(Failed(Apply("a", 30)) && Near(aircraft.modern[1].first, 90), "and nothing is written afterwards");
    }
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

void TestTankPriorities() {
    // A centre tank and two wing tanks, as in flight_model.cfg: the wings are filled first and emptied last.
    const std::string order = ",\"tankPriorities\":{\"tank-1\":1,\"tank-2\":2,\"tank-3\":2}";
    Load({ { 1, { 50, 500 } }, { 2, { 90, 100 } }, { 3, { 90, 100 } } });
    Apply("a", 15 * kGallon, "modern", 35, order);
    Run(1.1);
    Check(Near(aircraft.modern[1].first, 50) && Near(aircraft.modern[2].first, 97.5), "the tanks with the highest priority are filled first");
    Apply("b", 15 * kGallon, "modern", 35, order);
    Run(1.1);
    Check(Near(aircraft.modern[1].first, 60) && Near(aircraft.modern[2].first, 100) && Near(aircraft.modern[3].first, 100), "then the next ones");
    Apply("c", -70 * kGallon, "modern", 35, order);
    Run(1.1);
    Check(Near(aircraft.modern[1].first, 0) && Near(aircraft.modern[2].first, 95), "the tanks with the lowest priority are emptied first");
    Load({ { 1, { 50, 100 } }, { 2, { 0, 50 } } });
    Apply("d", 50 * kGallon, "modern", 35, ",\"tankPriorities\":{\"tank-1\":1}");
    Run(1.1);
    Check(Near(aircraft.modern[1].first, 75) && Near(aircraft.modern[2].first, 25), "an incomplete order is ignored");

    Load({}, false);
    aircraft.values["FUEL TOTAL QUANTITY"] = 60;
    aircraft.values["FUEL TOTAL CAPACITY"] = 300;
    for (const char* name : { "CENTER", "LEFT MAIN", "RIGHT MAIN" }) {
        aircraft.values[std::string("FUEL TANK ") + name + " QUANTITY"] = 20;
        aircraft.values[std::string("FUEL TANK ") + name + " CAPACITY"] = 100;
    }
    Capabilities();
    aircraft.sumsLegacyTanks = true;
    Apply("e", 40 * kGallon, "legacy");
    Run(1.1);
    Check(Near(aircraft.values["FUEL TANK CENTER QUANTITY"], 20) && Near(aircraft.values["FUEL TANK LEFT MAIN QUANTITY"], 40), "named wing tanks are filled before the centre tank");
}

void TestEngineSupplyTanks() {
    // The FlyByWire A380X: 11 tanks, and 5 of one gallon that its engine control fills and empties.
    static constexpr double capacities[] = { 2731.5, 7299.6, 9632, 12189.4, 7753.2, 7753.2, 12189.4, 9632, 7299.6, 2731.5, 6260.3 };
    static constexpr int priorities[] = { 2, 5, 3, 4, 5, 5, 4, 3, 5, 2, 1 };
    std::map<int, std::pair<double, double>> tanks;
    std::string order = ",\"tankPriorities\":{";
    for (int i = 0; i < 11; ++i) {
        tanks[i + 1] = { capacities[i] / 2, capacities[i] };
        order += (i == 0 ? "\"tank-" : ",\"tank-") + std::to_string(i + 1) + "\":" + std::to_string(priorities[i]);
    }
    for (int i = 12; i <= 16; ++i) tanks[i] = { 0.5, 1 };
    Load(tanks);
    Check(Fuel()["fuelState"]["tanks"].Size() == 11, "the engine supply tanks are not offered for refueling");
    const double before = ModernTotal();
    Apply("a", 20, "modern", 35, order + "}");
    // The aircraft puts the previous quantities back when more than 661 gallons per second arrive between two of its frames.
    double largestRate = 0;
    double previous = before;
    for (int i = 0; i < 66; ++i) {
        module_post_sim_systems_update(1.0f / 60);
        largestRate = std::max(largestRate, (ModernTotal() - previous) * 60);
        previous = ModernTotal();
    }
    Check(Near((ModernTotal() - before) * kGallon, 20) && StateOf(Query("a")) == "Completed", "the A380X receives the whole portion");
    Check(largestRate > 0 && largestRate < 661 / 5, "the flow stays far below the limit of its fuel protection");
    Check(Near(aircraft.modern[12].first, 0.5) && Near(aircraft.modern[11].first, capacities[10] / 2) && aircraft.modern[2].first > capacities[1] / 2,
        "the feed tanks are filled first and the supply tanks stay untouched");
    Load({ { 1, { 0.5, 1 } }, { 2, { 0.5, 2 } } });
    Check(Fuel()["fuelState"]["tanks"].Size() == 2, "an aircraft that has only small tanks keeps them");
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
    // What A32NX_Refuel.update does at the instant rate: set the tanks, and end when they already are at the targets.
    double burnGallons = 0;
    int steps = 0;
    const auto aircraftUpdate = [&] {
        if (started == 0) { for (auto& tank : aircraft.modern) tank.second.first -= burnGallons; return; }
        if (rate != 2) return;
        bool done = true;
        for (int i = 0; i < 5; ++i) {
            const double target = aircraft.values[std::string("L:A32NX_FUEL_") + desired[i] + "_DESIRED"];
            done = done && static_cast<int>(aircraft.modern[i + 1].first) == static_cast<int>(target);
            aircraft.modern[i + 1].first = aircraft.values[std::string("FUEL TANK ") + names5[i] + " QUANTITY"] = target;
        }
        if (done) started = 0;
        else ++steps;
    };
    const auto fly = [&](double seconds) { for (double t = 0; t < seconds; t += 1.0 / 30) { module_post_sim_systems_update(1.0f / 30); aircraftUpdate(); } };

    const auto capabilities = Capabilities();
    Check(MethodCount(capabilities) == 1 && FirstMethod(capabilities) == "a32nx-native", "the aircraft's own refueling is the only method");
    const double before = ModernTotal();
    Apply("a", 200, "a32nx-native");
    fly(0.55);
    const double half = (ModernTotal() - before) * kGallon;
    Check(half > 60 && half < 120 && rate == 2, "about half of the fuel has flowed after half of the time");
    Check(Near(aircraft.modern[1].first, 100) && Near(aircraft.modern[2].first, 100) && aircraft.modern[4].first > 110, "the outer tanks are filled first");
    fly(0.6);
    Check(StateOf(Query("a")) == "Running" && rate == 2, "the refueling stays on until the engine control has seen the new quantities");
    fly(0.6);
    Check(StateOf(Query("a")) == "Completed" && Near((ModernTotal() - before) * kGallon, 200) && steps >= 4, "the whole portion arrives in several steps");
    Check(rate == 1 && started == 0, "the crew's rate returns");

    burnGallons = 0.005;
    Apply("burn", -100, "a32nx-native");
    fly(2);
    Check(StateOf(Query("burn")) == "Completed" && Near(Query("burn")["operation"]["writtenKg"].GetDouble(), -100), "burned fuel does not disturb the transfer");
    burnGallons = 0;

    Apply("restore", 50, "a32nx-native");
    fly(1.45);
    aircraft.refusedLVarWrites = 2;
    fly(0.4);
    Check(StateOf(Query("restore")) == "Completed" && rate == 2, "the operation completes although the rate could not be restored");
    fly(1.2);
    Check(rate == 1 && started == 0, "the crew's rate is restored with the next attempt");

    Apply("b", 50, "a32nx-native");
    Run(7);
    Check(StateOf(Query("b")) == "Stopped" && rate == 1, "a refueling that does nothing is ended in time");
    const auto state = Fuel();
    Check(MethodCount(state) == 2 && FirstMethod(state) == "modern", "and the confirmed method is offered first");
    Check(FirstMethod(Capabilities()) == "a32nx-native", "until the aircraft is checked again");

    Apply("c", 50, "a32nx-native");
    Run(0.4);
    Check(rate == 2, "the refueling has started");
    module_deinit();
    Check(rate == 1 && started == 0, "unloading the bridge restores the crew's rate");
}

} // namespace

FsAVarId fsVarsGetAVarId(const char* name) { return IdOf(name); }
FsLVarId fsVarsGetLVarId(const char* name) {
    const auto key = std::string("L:") + name;
    return aircraft.values.count(key) != 0 ? IdOf(key) : FS_VAR_INVALID_ID;
}
// MSFS 2024 does not accept "Pounds per gallon" here (debug reports of 2027-01-01), although its list of units has it.
FsUnitId fsVarsGetUnitId(const char* name) {
    const std::string unit = name;
    return unit == "Bool" ? 0 : unit == "Number" ? 1 : unit == "Gallons" ? 2 : unit == "Pounds" ? 3 : -1;
}

FsVarError fsVarsAVarGet(FsAVarId id, FsUnitId, FsVarParamArray params, double* value, FsObjectId) {
    const auto& name = names[static_cast<size_t>(id)];
    if (params.size == 0) {
        const auto found = aircraft.values.find(name);
        if (aircraft.sumsLegacyTanks && name == "FUEL TOTAL QUANTITY") {
            *value = 0;
            for (const auto& item : aircraft.values)
                if (item.first.rfind("FUEL TANK ", 0) == 0 && item.first.find(" QUANTITY") != std::string::npos) *value += item.second;
            return FS_VAR_ERROR_NONE;
        }
        *value = found == aircraft.values.end() ? 0 : found->second;
        return FS_VAR_ERROR_NONE;
    }
    if (!aircraft.readable) return FS_VAR_ERROR_FAIL;
    const auto tank = aircraft.modern.find(static_cast<int>(params.index));
    *value = tank == aircraft.modern.end() ? 0 : name == "FUELSYSTEM TANK QUANTITY" ? tank->second.first :
        tank->second.second + (name == "FUELSYSTEM TANK CAPACITY" && aircraft.unusable.count(tank->first) != 0 ? aircraft.unusable[tank->first] : 0);
    return FS_VAR_ERROR_NONE;
}

FsVarError fsVarsAVarSet(FsAVarId id, FsUnitId, FsVarParamArray params, double value, FsObjectId) {
    if (!aircraft.acceptsWrites) return FS_VAR_ERROR_FAIL;
    if (params.size == 0) aircraft.values[names[static_cast<size_t>(id)]] = value;
    else {
        const int index = static_cast<int>(params.index);
        const double unusable = aircraft.unusable.count(index) != 0 ? aircraft.unusable[index] : 0;
        aircraft.modern.at(index).first = std::max(0.0, value - unusable - aircraft.lostPerWrite);
    }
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
    TestTankPriorities();
    TestEngineSupplyTanks();
    TestAirbusController();
    TestLateRequestsAndResults();
    TestShortReadFailures();
    TestUnusableFuel();
    TestWritesKeepUnusableFuel();
    TestProbeThatChangesFuelIsNotRepeated();
    TestMalformedRequests();
    if (failures == 0) std::printf("All bridge tests passed.\n");
    return failures == 0 ? 0 : 1;
}
