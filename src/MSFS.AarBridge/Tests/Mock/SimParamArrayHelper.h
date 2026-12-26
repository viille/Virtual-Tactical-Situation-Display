#pragma once
#include <MSFS/MSFS_Vars.h>
inline FsVarParamArray FsCreateParamArray(const char*, unsigned int index) { return { 1, index }; }
inline void FsDestroyParamArray(FsVarParamArray*) {}
