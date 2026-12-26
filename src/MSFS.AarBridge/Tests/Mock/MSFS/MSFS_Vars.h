#pragma once
using FsAVarId = int;
using FsLVarId = int;
using FsUnitId = int;
using FsObjectId = unsigned int;
using FsVarError = unsigned int;
constexpr FsVarError FS_VAR_ERROR_NONE = 0;
constexpr FsVarError FS_VAR_ERROR_FAIL = 0xFFFFFFFF;
constexpr int FS_VAR_INVALID_ID = -1;
constexpr FsObjectId FS_OBJECT_ID_USER_AIRCRAFT = 0;
struct FsVarParamArray { unsigned int size = 0; unsigned int index = 0; };
FsAVarId fsVarsGetAVarId(const char* name);
FsLVarId fsVarsGetLVarId(const char* name);
FsUnitId fsVarsGetUnitId(const char* name);
FsVarError fsVarsAVarGet(FsAVarId id, FsUnitId unit, FsVarParamArray params, double* value, FsObjectId object);
FsVarError fsVarsAVarSet(FsAVarId id, FsUnitId unit, FsVarParamArray params, double value, FsObjectId object);
FsVarError fsVarsLVarGet(FsLVarId id, FsUnitId unit, double* value);
FsVarError fsVarsLVarSet(FsLVarId id, FsUnitId unit, double value);
