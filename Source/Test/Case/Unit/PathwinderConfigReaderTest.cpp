/***************************************************************************************************
 * Pathwinder
 *   Path redirection for files, directories, and registry entries.
 ***************************************************************************************************
 * Authored by Samuel Grossman
 * Copyright (c) 2022-2025
 ***********************************************************************************************//**
 * @file PathwinderConfigReaderTest.cpp
 *   Unit tests for configuration file reading and parsing functionality.
 **************************************************************************************************/

#include "PathwinderConfigReader.h"
#include "Globals.h"

#include <string_view>

#include <Infra/Core/Configuration.h>
#include <Infra/Core/TemporaryBuffer.h>
#include <Infra/Test/TestCase.h>

namespace PathwinderTest
{
  using namespace ::Pathwinder;
  using ::Infra::Configuration::ConfigurationData;

  /// Converts the specified configuration data object into a configuration file and then passes
  /// it through a reader object for parsing. Upon completion, verifies that the contents and
  /// error state of the resulting configuration data matches the input object.
  static void TestConfigurationFileRead(const ConfigurationData& expectedConfigurationData)
  {
    Infra::TemporaryString configurationFile =
        expectedConfigurationData.ToConfigurationFileString();
    ConfigurationData actualConfigurationData =
        PathwinderConfigReader().ReadInMemoryConfigurationFile(configurationFile);
    TEST_ASSERT(actualConfigurationData == expectedConfigurationData);
  }

  // Verifies that global section values can be successfully parsed.
  TEST_CASE(PathwinderConfigReader_GlobalSection)
  {
    const ConfigurationData configurationData(
        {{L"",
          {
              {L"LogLevel", 4},
          }}});

    TestConfigurationFileRead(configurationData);
  }

  // Verifies that variable definitions can be successfully parsed. The definition section accepts
  // arbitrary variable names and string values.
  TEST_CASE(PathwinderConfigReader_VariableDefinitions)
  {
    const ConfigurationData configurationData(
        {{L"Definitions",
          {{L"MyUserName", L"%USERNAME%"},
           {L"MyUserProfileDirectory", L"%HOMEDRIVE%%HOMEPATH%"},
           {L"ArbitraryDirectory", L"C:\\SomePath\\ToADirectory\\UsefulAsAVariable"},
           {L"__Another.Variable-value", L"Val?+ue(1[23]4).*"}}}});

    TestConfigurationFileRead(configurationData);
  }

  // Verifies that multiple filesystem rules can be successfully parsed.
  TEST_CASE(PathwinderConfigReader_FilesystemRules)
  {
    ConfigurationData configurationData(
        {{L"FilesystemRule:NoFilePatterns",
          {{L"OriginDirectory", L"C:\\OriginDirectory1"},
           {L"TargetDirectory", L"C:\\TargetDirectory1"}}},
         {L"FilesystemRule:OneFilePattern",
          {{L"OriginDirectory", L"C:\\OriginDirectory2"},
           {L"TargetDirectory", L"C:\\TargetDirectory2"},
           {L"FilePattern", L"*.txt"}}},
         {L"FilesystemRule:MultipleFilePatterns",
          {{L"OriginDirectory", L"C:\\OriginDirectory3"},
           {L"TargetDirectory", L"C:\\TargetDirectory3"},
           {L"FilePattern", {L"*.txt", L"*.bin", L"*.log", L"savedata???.sav"}}}}});

    TestConfigurationFileRead(configurationData);
  }

  // Verifies the [ChildProcessInjection] section, including repeated ExcludeSubstring keys and the
  // default-off behavior when the section is absent.
  TEST_CASE(ChildProcessInjectionSettings_DefaultDisabled)
  {
    Globals::ChildProcessInjectionSettings settings;
    TEST_ASSERT(false == settings.Enabled);
    TEST_ASSERT(settings.ExcludeSubstrings.empty());
  }

  TEST_CASE(ChildProcessInjectionSettings_LoadedSection)
  {
    const ConfigurationData configurationData(
        {{L"ChildProcessInjection",
          {{L"Enabled", true},
           {L"ExcludeSubstring", {L"--type=compute-only-renderer", L"SkipMe"}}}}});

    Infra::TemporaryString configurationFile =
        configurationData.ToConfigurationFileString();
    PathwinderConfigReader reader;
    const ConfigurationData parsed = reader.ReadInMemoryConfigurationFile(configurationFile);
    TEST_ASSERT(false == reader.HasErrorMessages());

    Globals::ChildProcessInjectionSettings settings;
    Globals::ApplyChildProcessInjectionConfiguration(parsed, settings);
    TEST_ASSERT(true == settings.Enabled);
    TEST_ASSERT(2 == settings.ExcludeSubstrings.size());
    TEST_ASSERT(true == settings.IsExcluded(L"AcroCEF.exe --type=compute-only-renderer"));
    TEST_ASSERT(true == settings.IsExcluded(L"tool.exe --skipme --other"));
    TEST_ASSERT(false == settings.IsExcluded(L"AdobeCollabSync.exe --type=collab-renderer"));
  }

  TEST_CASE(ChildProcessInjectionSettings_EmptyExclusionDoesNotMatch)
  {
    Globals::ChildProcessInjectionSettings settings;
    settings.Enabled = true;
    settings.ExcludeSubstrings = {L"", L"--type=renderer"};

    TEST_ASSERT(false == settings.IsExcluded(L"any command line"));
    TEST_ASSERT(true == settings.IsExcluded(L"child --TYPE=renderer --x"));
    TEST_ASSERT(false == settings.IsExcluded(L""));
    TEST_ASSERT(false == settings.IsExcluded(L"short"));
  }

  TEST_CASE(ChildProcessInjectionSettings_ConfigurationRoundTrip)
  {
    const ConfigurationData expectedConfigurationData(
        {{L"ChildProcessInjection",
          {{L"Enabled", true},
           {L"ExcludeSubstring",
            {L"--type=compute-only-renderer", L"--custom-skip-token"}}}}});

    Infra::TemporaryString configurationFile =
        expectedConfigurationData.ToConfigurationFileString();
    PathwinderConfigReader reader;
    const ConfigurationData actualConfigurationData =
        reader.ReadInMemoryConfigurationFile(configurationFile);

    TEST_ASSERT(false == reader.HasErrorMessages());
    TEST_ASSERT(actualConfigurationData == expectedConfigurationData);

    Globals::ChildProcessInjectionSettings settings;
    Globals::ApplyChildProcessInjectionConfiguration(actualConfigurationData, settings);

    TEST_ASSERT(true == settings.Enabled);
    TEST_ASSERT(2 == settings.ExcludeSubstrings.size());
    TEST_ASSERT(true == settings.IsExcluded(
                           L"\"C:\\Program Files\\Adobe\\Acrobat.exe\" "
                           L"--type=compute-only-renderer --ipc-rdr-channel=1"));
    TEST_ASSERT(true == settings.IsExcluded(L"tool.exe --CUSTOM-SKIP-TOKEN=x"));
    TEST_ASSERT(false == settings.IsExcluded(
                           L"AdobeCollabSync.exe -c --type=collab-renderer --proc=1"));
    TEST_ASSERT(false == settings.IsExcluded(L"AcroCEF.exe --locale=zh-CN"));
  }

  TEST_CASE(ChildProcessInjectionSettings_AbsentSectionDisablesHook)
  {
    Globals::ChildProcessInjectionSettings settings;
    settings.Enabled = true;
    settings.ExcludeSubstrings = {L"stale-exclusion"};

    const ConfigurationData configurationData(
        {{L"", {{L"LogLevel", 3}}}});
    Globals::ApplyChildProcessInjectionConfiguration(configurationData, settings);

    TEST_ASSERT(false == settings.Enabled);
    TEST_ASSERT(settings.ExcludeSubstrings.empty());
    TEST_ASSERT(false == settings.IsExcluded(L"Acrobat.exe --type=compute-only-renderer"));
  }

  // The CreateProcessAsUserW hook is an independent opt-in mechanism. Its section must parse even
  // when the old ChildProcessInjection section is absent, and applying it must not depend on CPIW.
  TEST_CASE(CreateProcessAsUserInjectionSettings_DefaultDisabled)
  {
    Globals::ChildProcessInjectionSettings settings;
    TEST_ASSERT(false == settings.Enabled);
    TEST_ASSERT(settings.ExcludeSubstrings.empty());
    TEST_ASSERT(false == settings.IsExcluded(L"AdobeCollabSync.exe --type=collab-renderer"));
  }

  TEST_CASE(CreateProcessAsUserInjectionSettings_ConfigurationRoundTrip)
  {
    const ConfigurationData expectedConfigurationData(
        {{L"CreateProcessAsUserInjection",
          {{L"Enabled", true},
           {L"ExcludeSubstring",
            {L"--type=compute-only-renderer", L"--custom-skip-token"}}}}});

    Infra::TemporaryString configurationFile =
        expectedConfigurationData.ToConfigurationFileString();
    PathwinderConfigReader reader;
    const ConfigurationData actualConfigurationData =
        reader.ReadInMemoryConfigurationFile(configurationFile);

    TEST_ASSERT(false == reader.HasErrorMessages());
    TEST_ASSERT(actualConfigurationData == expectedConfigurationData);

    Globals::ChildProcessInjectionSettings settings;
    Globals::ApplyCreateProcessAsUserInjectionConfiguration(actualConfigurationData, settings);

    TEST_ASSERT(true == settings.Enabled);
    TEST_ASSERT(2 == settings.ExcludeSubstrings.size());
    TEST_ASSERT(true == settings.IsExcluded(
                           L"\"C:\\Program Files\\Adobe\\Acrobat.exe\" "
                           L"--type=compute-only-renderer --ipc-rdr-channel=1"));
    TEST_ASSERT(true == settings.IsExcluded(L"tool.exe --CUSTOM-SKIP-TOKEN=x"));
    TEST_ASSERT(false == settings.IsExcluded(
                           L"AdobeCollabSync.exe -c --type=collab-renderer --proc=1"));
    TEST_ASSERT(false == settings.IsExcluded(L"AcroCEF.exe --locale=zh-CN"));
  }

  TEST_CASE(CreateProcessAsUserInjectionSettings_AbsentSectionClearsOldValues)
  {
    Globals::ChildProcessInjectionSettings settings;
    settings.Enabled = true;
    settings.ExcludeSubstrings = {L"stale-exclusion"};

    const ConfigurationData configurationData({{L"", {{L"LogLevel", 3}}}});
    Globals::ApplyCreateProcessAsUserInjectionConfiguration(configurationData, settings);

    TEST_ASSERT(false == settings.Enabled);
    TEST_ASSERT(settings.ExcludeSubstrings.empty());
  }
} // namespace PathwinderTest
