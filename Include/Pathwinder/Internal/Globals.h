/***************************************************************************************************
 * Pathwinder
 *   Path redirection for files, directories, and registry entries.
 ***************************************************************************************************
 * Authored by Samuel Grossman
 * Copyright (c) 2022-2025
 ***********************************************************************************************//**
 * @file Globals.h
 *   Declaration of a namespace for storing and retrieving global data. Intended for
 *   miscellaneous data elements with no other suitable place.
 **************************************************************************************************/

#pragma once

#include <string>
#include <unordered_set>
#include <vector>

#include <Infra/Core/Resolver.h>

#include "ApiWindows.h"

#ifndef PATHWINDER_SKIP_CONFIG
#include <Infra/Core/Configuration.h>
#endif

namespace Infra
{
  namespace Configuration
  {
    class ConfigurationData;
  }
}

namespace Pathwinder
{
  namespace Globals
  {
    /// Performs run-time initialization. This function only performs operations that are safe to
    /// perform within a DLL entry point.
    void Initialize(void);

    /// Manages a globally-shared resolver object that contains Pathwinder-specific definitions read
    /// from a configuration file. This is for the purpose of dynamic reference resolution.
    /// @return Mutable reference to the global resolver object.
    Infra::Resolver& ResolverWithConfiguredDefinitions(void);

    /// Retrieves a reference to a global data structure that holds temporary directory paths to
    /// clean up when Pathwinder is unloaded.
    std::unordered_set<std::wstring>& TemporaryPathsToClean(void);

    /// Settings for the optional CreateProcessInternalW hook, loaded from the
    /// [ChildProcessInjection] ini section during Globals::Initialize. Disabled by default.
    struct ChildProcessInjectionSettings
    {
      bool Enabled = false;
      std::vector<std::wstring> ExcludeSubstrings;

      /// True if the given child command line contains any configured exclusion substring.
      bool IsExcluded(std::wstring_view commandLine) const;
    };

    /// Sets/gets the child-process-injection settings loaded from configuration. Set during
    /// initialization before hooks are installed. Pointer is non-owning and valid for the
    /// lifetime of the process.
    void SetChildProcessInjectionSettings(const ChildProcessInjectionSettings* settings);
    const ChildProcessInjectionSettings* GetChildProcessInjectionSettings(void);

    /// Sets/gets the settings of the independent CreateProcessAsUserW hook.
    void SetCreateProcessAsUserInjectionSettings(const ChildProcessInjectionSettings* settings);
    const ChildProcessInjectionSettings* GetCreateProcessAsUserInjectionSettings(void);

    /// Applies the [ChildProcessInjection] section from already-parsed configuration data to an
    /// output settings object. Kept separate from Globals::Initialize so the real configuration
    /// path can be exercised by unit tests without reading a file or changing process globals.
    void ApplyChildProcessInjectionConfiguration(
        const Infra::Configuration::ConfigurationData& configData,
        ChildProcessInjectionSettings& settings);

    /// Applies the [CreateProcessAsUserInjection] section from parsed configuration data.
    void ApplyCreateProcessAsUserInjectionConfiguration(
        const Infra::Configuration::ConfigurationData& configData,
        ChildProcessInjectionSettings& settings);

  } // namespace Globals
} // namespace Pathwinder
