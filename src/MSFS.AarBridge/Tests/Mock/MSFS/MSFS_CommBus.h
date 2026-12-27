#pragma once
enum FsCommBusBroadcastFlags { FsCommBusBroadcast_SimConnect = 4 };
using FsCommBusCallback = void (*)(const char*, unsigned int, void*);
bool fsCommBusRegister(const char* name, FsCommBusCallback callback, void* context);
bool fsCommBusUnregisterOneEvent(const char* name, FsCommBusCallback callback, void* context);
bool fsCommBusCall(const char* name, const char* data, unsigned int size, FsCommBusBroadcastFlags target);
