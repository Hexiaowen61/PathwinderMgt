/***************************************************************************************************
 * Pathwinder
 *   Path redirection for files, directories, and registry entries.
 ***************************************************************************************************
 * Authored by Samuel Grossman
 * Copyright (c) 2022-2025
 ***********************************************************************************************//**
 * @file FilesystemDirectorExcludeTest.cpp
 *   Unit tests for filesystem rules that exclude a directory from redirection, which allows a
 *   directory to be carved out of a broader redirection rule.
 **************************************************************************************************/

#include <map>
#include <string>
#include <string_view>
#include <vector>

#include <Infra/Core/Configuration.h>
#include <Infra/Test/TestCase.h>

#include "FilesystemDirector.h"
#include "FilesystemDirectorBuilder.h"
#include "FilesystemInstruction.h"
#include "Globals.h"
#include "MockFilesystemOperations.h"
#include "PathwinderConfigReader.h"

namespace PathwinderTest
{
  using namespace ::Pathwinder;

  /// Origin directory of the broader redirection rule used by these test cases.
  static constexpr std::wstring_view kParentOriginDirectory = L"C:\\Users";

  /// Target directory of the broader redirection rule used by these test cases.
  static constexpr std::wstring_view kParentTargetDirectory = L"D:\\Sandbox\\Users";

  /// Origin directory of the exclusion rule used by these test cases. It is nested inside the
  /// origin directory of the broader redirection rule.
  static constexpr std::wstring_view kExcludeOriginDirectory =
      L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin";

  /// Name of the broader redirection rule.
  static constexpr std::wstring_view kParentRuleName = L"Users";

  /// Name of the exclusion rule.
  static constexpr std::wstring_view kExcludeRuleName = L"ExcludeQQPinyin";

  /// Type alias for holding filesystem rules created in-line inside individual test cases.
  using TFilesystemRulesByName = std::map<std::wstring_view, FilesystemRule>;

  /// Convenience function for constructing a filesystem director object from a map of rules.
  /// Performs some of the same operations that a filesystem director builder would do internally
  /// but without any of the filesystem consistency checks. Assumes all strings used in filesystem
  /// rules are owned by the test case and therefore does not transfer ownership to the filesystem
  /// director object.
  /// @param [in] filesystemRules Map of filesystem rule names to filesystem rules, which is
  /// consumed using move semantics.
  /// @return Newly-constructed filesystem director object.
  static FilesystemDirector MakeFilesystemDirector(TFilesystemRulesByName&& filesystemRules)
  {
    TFilesystemRulePrefixTree filesystemRulesByOriginDirectory;
    TFilesystemRuleIndexByName filesystemRulesByName;

    for (auto& filesystemRulePair : filesystemRules)
    {
      const auto destinationRelatedRulesContainerNode =
          filesystemRulesByOriginDirectory
              .Emplace(filesystemRulePair.second.GetOriginDirectoryFullPath())
              .first;
      TEST_ASSERT(nullptr != destinationRelatedRulesContainerNode);

      const auto createResult =
          destinationRelatedRulesContainerNode->Data().InsertRule(std::move(filesystemRulePair.second));
      TEST_ASSERT(true == createResult.second);

      filesystemRulesByName.emplace(createResult.first->GetName(), createResult.first);
    }

    return FilesystemDirector(
        std::move(filesystemRulesByOriginDirectory), std::move(filesystemRulesByName));
  }

  /// Convenience function for constructing a filesystem director object that contains a broader
  /// redirection rule with a nested exclusion rule.
  /// @return Newly-constructed filesystem director object.
  static FilesystemDirector MakeParentAndExcludeFilesystemDirector(void)
  {
    return MakeFilesystemDirector({
        {kParentRuleName, FilesystemRule(kParentRuleName, kParentOriginDirectory, kParentTargetDirectory)},
        {kExcludeRuleName,
         FilesystemRule(
             kExcludeRuleName, kExcludeOriginDirectory, L"", {}, ERedirectMode::Simple, true)},
    });
  }

  // Verifies that an exclusion rule nested inside the origin directory of a broader redirection
  // rule takes precedence for paths it covers, while all other paths continue to be redirected by
  // the broader rule.
  TEST_CASE(FilesystemDirectorExclude_FileOperation_ChildExclusionOverridesParentRedirection)
  {
    MockFilesystemOperations mockFilesystem;

    const FilesystemDirector director(MakeParentAndExcludeFilesystemDirector());

    // The exclusion rule is the most specific match for anything inside its origin directory.
    const RelatedFilesystemRuleContainer* excludedRules = director.SelectRulesForPath(
        L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin\\User Data\\QQ.dat");
    TEST_ASSERT(nullptr != excludedRules);
    TEST_ASSERT(true == excludedRules->AnyRule().IsExcludeRule());

    // Nothing inside the excluded directory is redirected.
    constexpr std::wstring_view kExcludedFilePaths[] = {
        L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin\\User Data\\QQ.dat",
        L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin\\dict\\user.ini",
        L"C:\\users\\testuser\\appdata\\roaming\\tencent\\qqpinyin\\LOG\\log.txt",
    };

    for (const std::wstring_view excludedFilePath : kExcludedFilePaths)
    {
      const FileOperationInstruction actualInstruction = director.GetInstructionForFileOperation(
          excludedFilePath, FileAccessMode::ReadWrite(), CreateDisposition::OpenExistingFile());
      TEST_ASSERT(actualInstruction == FileOperationInstruction::NoRedirectionOrInterception());
    }

    // Paths elsewhere under the broader rule's origin directory are still redirected normally.
    constexpr std::wstring_view kRedirectedFilePaths[] = {
        L"C:\\Users\\TestUser\\Documents\\report.docx",
        L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQ\\user.dat",
        L"C:\\Users\\TestUser\\AppData\\Roaming\\SomeOtherPinyin\\data.bin",
    };

    for (const std::wstring_view redirectedFilePath : kRedirectedFilePaths)
    {
      std::wstring expectedRedirectedPath(kParentTargetDirectory);
      expectedRedirectedPath.append(redirectedFilePath.substr(kParentOriginDirectory.length()));

      const FileOperationInstruction actualInstruction = director.GetInstructionForFileOperation(
          redirectedFilePath, FileAccessMode::ReadWrite(), CreateDisposition::OpenExistingFile());
      TEST_ASSERT(
          actualInstruction ==
          FileOperationInstruction::SimpleRedirectTo(
              expectedRedirectedPath.c_str(), EAssociateNameWithHandle::Unredirected));
    }
  }

  // Verifies that opening the excluded directory itself, both with and without a trailing
  // backslash, results in no redirection.
  TEST_CASE(FilesystemDirectorExclude_FileOperation_ExcludedDirectoryItselfNotRedirected)
  {
    MockFilesystemOperations mockFilesystem;

    const FilesystemDirector director(MakeParentAndExcludeFilesystemDirector());

    constexpr std::wstring_view kExcludedDirectoryPaths[] = {
        kExcludeOriginDirectory, L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin\\"};

    for (const std::wstring_view excludedDirectoryPath : kExcludedDirectoryPaths)
    {
      const FileOperationInstruction actualInstruction = director.GetInstructionForFileOperation(
          excludedDirectoryPath, FileAccessMode::ReadWrite(), CreateDisposition::OpenExistingFile());
      TEST_ASSERT(actualInstruction == FileOperationInstruction::NoRedirectionOrInterception());
    }

    // The parent directory of the excluded directory is still redirected, only the excluded
    // directory itself and its descendants are passed through.
    const FileOperationInstruction parentInstruction = director.GetInstructionForFileOperation(
        L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent",
        FileAccessMode::ReadWrite(),
        CreateDisposition::OpenExistingFile());
    TEST_ASSERT(
        parentInstruction ==
        FileOperationInstruction::SimpleRedirectTo(
            L"D:\\Sandbox\\Users\\TestUser\\AppData\\Roaming\\Tencent",
            EAssociateNameWithHandle::Unredirected));
  }

  // Verifies that enumerating the contents of an excluded directory passes the query through
  // unmodified, since the directory handle was opened without any redirection.
  TEST_CASE(FilesystemDirectorExclude_DirectoryEnumeration_ExcludedDirectoryPassThrough)
  {
    const FilesystemDirector director(MakeParentAndExcludeFilesystemDirector());

    const DirectoryEnumerationInstruction expectedDirectoryEnumerationInstruction =
        DirectoryEnumerationInstruction::EnumerateDirectories(
            {DirectoryEnumerationInstruction::SingleDirectoryEnumeration::IncludeAllFilenames(
                EDirectoryPathSource::RealOpenedPath)});

    const DirectoryEnumerationInstruction actualDirectoryEnumerationInstruction =
        director.GetInstructionForDirectoryEnumeration(
            kExcludeOriginDirectory, kExcludeOriginDirectory);

    TEST_ASSERT(actualDirectoryEnumerationInstruction == expectedDirectoryEnumerationInstruction);
  }

  // Verifies that an exclusion rule can be created programmatically without supplying a target
  // directory, and that no target directory information is retained for it.
  TEST_CASE(FilesystemDirectorBuilderExclude_AddRule_Success)
  {
    FilesystemDirectorBuilder directorBuilder;

    auto maybeRule = directorBuilder.AddRule(
        L"ExcludeQQPinyin", kExcludeOriginDirectory, L"", {}, ERedirectMode::Simple, true);
    TEST_ASSERT(true == maybeRule.HasValue());

    const FilesystemRule& rule = *maybeRule.Value();
    TEST_ASSERT(true == rule.IsExcludeRule());
    TEST_ASSERT(rule.GetName() == L"ExcludeQQPinyin");
    TEST_ASSERT(rule.GetOriginDirectoryFullPath() == kExcludeOriginDirectory);
    TEST_ASSERT(true == rule.GetTargetDirectoryFullPath().empty());
    TEST_ASSERT(false == rule.HasFilePatterns());

    // The origin directory is registered but the empty target directory is not.
    TEST_ASSERT(true == directorBuilder.HasOriginDirectory(kExcludeOriginDirectory));
    TEST_ASSERT(false == directorBuilder.HasTargetDirectory(L""));
  }

  // Verifies that a target directory, file patterns, and redirection mode supplied alongside an
  // exclusion rule are all ignored.
  TEST_CASE(FilesystemDirectorBuilderExclude_AddRule_IgnoredTargetAndFilePatterns)
  {
    FilesystemDirectorBuilder directorBuilder;

    auto maybeRule = directorBuilder.AddRule(
        L"ExcludeQQPinyin",
        kExcludeOriginDirectory,
        L"E:\\SomewhereElse",
        {L"*.log"},
        ERedirectMode::Overlay,
        true);
    TEST_ASSERT(true == maybeRule.HasValue());

    const FilesystemRule& rule = *maybeRule.Value();
    TEST_ASSERT(true == rule.IsExcludeRule());
    TEST_ASSERT(true == rule.GetTargetDirectoryFullPath().empty());
    TEST_ASSERT(false == rule.HasFilePatterns());
    TEST_ASSERT(false == directorBuilder.HasTargetDirectory(L"E:\\SomewhereElse"));
  }

  // Verifies that a filesystem director object containing a broader redirection rule with a nested
  // exclusion rule can be built successfully.
  TEST_CASE(FilesystemDirectorBuilderExclude_Build_Success_ParentAndChildExclusion)
  {
    MockFilesystemOperations mockFilesystem;
    mockFilesystem.AddDirectory(L"C:");
    mockFilesystem.AddDirectory(kParentOriginDirectory);
    mockFilesystem.AddDirectory(kExcludeOriginDirectory);

    FilesystemDirectorBuilder directorBuilder;
    TEST_ASSERT(directorBuilder
                    .AddRule(std::wstring(kParentRuleName), kParentOriginDirectory, kParentTargetDirectory)
                    .HasValue());
    TEST_ASSERT(directorBuilder
                    .AddRule(std::wstring(kExcludeRuleName), kExcludeOriginDirectory, L"", {}, ERedirectMode::Simple, true)
                    .HasValue());

    auto buildResult = directorBuilder.Build();
    TEST_ASSERT(true == buildResult.HasValue());

    FilesystemDirector director = std::move(buildResult.Value());
    TEST_ASSERT(2 == director.CountOfRules());
    TEST_ASSERT(nullptr != director.FindRuleByName(kExcludeRuleName));
    TEST_ASSERT(true == director.FindRuleByName(kExcludeRuleName)->IsExcludeRule());
  }

  // Verifies that building succeeds for an exclusion rule whose origin directory does not exist at
  // all, and that no filesystem rules are auto-generated for the missing parents of the excluded
  // directory (which would be redirection rules and thus work against the exclusion).
  TEST_CASE(FilesystemDirectorBuilderExclude_Build_Success_ExcludedDirectoryDoesNotExist)
  {
    MockFilesystemOperations mockFilesystem;
    mockFilesystem.AddDirectory(L"C:");

    FilesystemDirectorBuilder directorBuilder;
    TEST_ASSERT(directorBuilder
                    .AddRule(std::wstring(kParentRuleName), kParentOriginDirectory, kParentTargetDirectory)
                    .HasValue());
    TEST_ASSERT(directorBuilder
                    .AddRule(std::wstring(kExcludeRuleName), kExcludeOriginDirectory, L"", {}, ERedirectMode::Simple, true)
                    .HasValue());

    Globals::TemporaryPathsToClean().clear();

    auto buildResult = directorBuilder.Build();
    TEST_ASSERT(true == buildResult.HasValue());
    TEST_ASSERT(2 == buildResult.Value().CountOfRules());
    TEST_ASSERT(0 == Globals::TemporaryPathsToClean().size());
  }

  // Verifies that a non-exclusion rule cannot be added using an origin directory that already has
  // an exclusion rule.
  TEST_CASE(FilesystemDirectorBuilderExclude_AddRule_Failure_ExclusionRuleExistsForOrigin)
  {
    FilesystemDirectorBuilder directorBuilder;

    TEST_ASSERT(directorBuilder
                    .AddRule(L"ExcludeQQPinyin", kExcludeOriginDirectory, L"", {}, ERedirectMode::Simple, true)
                    .HasValue());

    auto maybeRule = directorBuilder.AddRule(
        L"ConflictingRule", kExcludeOriginDirectory, L"E:\\SomeTargetDirectory");
    TEST_ASSERT(true == maybeRule.HasError());
    TEST_ASSERT(maybeRule.Error().AsStringView().contains(L"exclusion"));
  }

  // Verifies that an exclusion rule cannot be added using an origin directory that already has a
  // non-exclusion rule.
  TEST_CASE(FilesystemDirectorBuilderExclude_AddRule_Failure_NonExclusionRuleExistsForOrigin)
  {
    FilesystemDirectorBuilder directorBuilder;

    TEST_ASSERT(directorBuilder
                    .AddRule(std::wstring(kParentRuleName), kParentOriginDirectory, kParentTargetDirectory)
                    .HasValue());

    auto maybeRule = directorBuilder.AddRule(
        L"ExcludeUsers", kParentOriginDirectory, L"", {}, ERedirectMode::Simple, true);
    TEST_ASSERT(true == maybeRule.HasError());
    TEST_ASSERT(maybeRule.Error().AsStringView().contains(L"exclusion"));
  }

  // Verifies that two exclusion rules cannot share the same origin directory.
  TEST_CASE(FilesystemDirectorBuilderExclude_AddRule_Failure_DuplicateExclusionOrigin)
  {
    FilesystemDirectorBuilder directorBuilder;

    TEST_ASSERT(directorBuilder
                    .AddRule(std::wstring(kExcludeRuleName), kExcludeOriginDirectory, L"", {}, ERedirectMode::Simple, true)
                    .HasValue());

    auto maybeRule = directorBuilder.AddRule(
        L"ExcludeQQPinyin2", kExcludeOriginDirectory, L"", {}, ERedirectMode::Simple, true);
    TEST_ASSERT(true == maybeRule.HasError());
    TEST_ASSERT(maybeRule.Error().AsStringView().contains(L"exclusion"));
  }

  // Verifies that an exclusion rule can be created from a configuration section that has no target
  // directory, and that any other rule settings present in the section are ignored.
  TEST_CASE(FilesystemDirectorBuilderExclude_AddRuleFromConfigurationSection_Success)
  {
    FilesystemDirectorBuilder directorBuilder;

    Infra::Configuration::Section excludeConfigSection = {
        {L"OriginDirectory", kExcludeOriginDirectory},
        {L"Exclude", true},
    };

    auto maybeRule =
        directorBuilder.AddRuleFromConfigurationSection(L"ExcludeQQPinyin", excludeConfigSection);
    TEST_ASSERT(true == maybeRule.HasValue());
    TEST_ASSERT(true == maybeRule.Value()->IsExcludeRule());
    TEST_ASSERT(
        maybeRule.Value()->GetOriginDirectoryFullPath() == kExcludeOriginDirectory);
    TEST_ASSERT(true == maybeRule.Value()->GetTargetDirectoryFullPath().empty());

    Infra::Configuration::Section excludeConfigSectionWithIgnoredSettings = {
        {L"OriginDirectory", L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\WeChat"},
        {L"TargetDirectory", L"E:\\IgnoredTarget"},
        {L"RedirectMode", L"Overlay"},
        {L"FilePattern", L"*.ignored"},
        {L"Exclude", true},
    };

    auto maybeRuleWithIgnoredSettings = directorBuilder.AddRuleFromConfigurationSection(
        L"ExcludeWeChat", excludeConfigSectionWithIgnoredSettings);
    TEST_ASSERT(true == maybeRuleWithIgnoredSettings.HasValue());
    TEST_ASSERT(true == maybeRuleWithIgnoredSettings.Value()->IsExcludeRule());
    TEST_ASSERT(true == maybeRuleWithIgnoredSettings.Value()->GetTargetDirectoryFullPath().empty());
    TEST_ASSERT(false == maybeRuleWithIgnoredSettings.Value()->HasFilePatterns());
  }

  // Verifies that a configuration section without an exclusion setting continues to require a
  // target directory and is not treated as an exclusion rule.
  TEST_CASE(FilesystemDirectorBuilderExclude_AddRuleFromConfigurationSection_NominalRuleUnaffected)
  {
    FilesystemDirectorBuilder directorBuilder;

    Infra::Configuration::Section missingTargetDirectoryConfigSection = {
        {L"OriginDirectory", kParentOriginDirectory},
    };

    auto maybeMissingTargetRule = directorBuilder.AddRuleFromConfigurationSection(
        L"MissingTarget", missingTargetDirectoryConfigSection);
    TEST_ASSERT(true == maybeMissingTargetRule.HasError());
    TEST_ASSERT(maybeMissingTargetRule.Error().AsStringView().contains(L"target directory"));

    Infra::Configuration::Section nominalConfigSection = {
        {L"OriginDirectory", kParentOriginDirectory},
        {L"TargetDirectory", kParentTargetDirectory},
        {L"Exclude", false},
    };

    auto maybeNominalRule =
        directorBuilder.AddRuleFromConfigurationSection(L"Users", nominalConfigSection);
    TEST_ASSERT(true == maybeNominalRule.HasValue());
    TEST_ASSERT(false == maybeNominalRule.Value()->IsExcludeRule());
    TEST_ASSERT(maybeNominalRule.Value()->GetTargetDirectoryFullPath() == kParentTargetDirectory);
  }

  // Verifies that a configuration data object containing a broader redirection rule and a nested
  // exclusion rule, in the same form the manager writes it, produces a working filesystem
  // director object.
  TEST_CASE(FilesystemDirectorBuilderExclude_BuildFromConfigurationData_Success)
  {
    MockFilesystemOperations mockFilesystem;
    mockFilesystem.AddDirectory(L"C:");
    mockFilesystem.AddDirectory(kParentOriginDirectory);
    mockFilesystem.AddDirectory(kExcludeOriginDirectory);

    Infra::Configuration::ConfigurationData configData = {
        {L"FilesystemRule:Users",
         {{L"OriginDirectory", kParentOriginDirectory},
          {L"TargetDirectory", kParentTargetDirectory},
          {L"RedirectMode", L"Simple"}}},
        {L"FilesystemRule:ExcludeQQPinyin",
         {{L"OriginDirectory", kExcludeOriginDirectory}, {L"Exclude", true}}},
    };

    auto buildResult = FilesystemDirectorBuilder::BuildFromConfigurationData(configData);
    TEST_ASSERT(true == buildResult.has_value());

    FilesystemDirector director = std::move(buildResult.value());
    TEST_ASSERT(2 == director.CountOfRules());

    const FilesystemRule* excludeRule = director.FindRuleByName(L"ExcludeQQPinyin");
    TEST_ASSERT(nullptr != excludeRule);
    TEST_ASSERT(true == excludeRule->IsExcludeRule());

    const FileOperationInstruction excludedInstruction = director.GetInstructionForFileOperation(
        L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin\\User Data\\QQ.dat",
        FileAccessMode::ReadWrite(),
        CreateDisposition::OpenExistingFile());
    TEST_ASSERT(excludedInstruction == FileOperationInstruction::NoRedirectionOrInterception());

    const FileOperationInstruction redirectedInstruction = director.GetInstructionForFileOperation(
        L"C:\\Users\\TestUser\\Documents\\report.docx",
        FileAccessMode::ReadWrite(),
        CreateDisposition::OpenExistingFile());
    TEST_ASSERT(
        redirectedInstruction ==
        FileOperationInstruction::SimpleRedirectTo(
            L"D:\\Sandbox\\Users\\TestUser\\Documents\\report.docx",
            EAssociateNameWithHandle::Unredirected));
  }
  // Verifies that a configuration file string written in the form the manager produces, including
  // an exclusion rule section with no target directory and a non-ASCII rule name, parses and
  // produces a working filesystem director object.
  TEST_CASE(FilesystemDirectorBuilderExclude_ConfigurationFileString_ParentAndExclusion)
  {
    MockFilesystemOperations mockFilesystem;
    mockFilesystem.AddDirectory(L"C:");
    mockFilesystem.AddDirectory(kParentOriginDirectory);
    mockFilesystem.AddDirectory(kExcludeOriginDirectory);

    constexpr std::wstring_view kConfigurationFileString =
        L"[FilesystemRule:Users]\n"
        L"OriginDirectory = C:\\Users\n"
        L"TargetDirectory = D:\\Sandbox\\Users\n"
        L"\n"
        L"[FilesystemRule:\u6392\u9664QQ\u62fc\u97f3]\n"
        L"OriginDirectory = C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin\n"
        L"Exclude = true\n";

    Infra::Configuration::ConfigurationData configurationData =
        PathwinderConfigReader().ReadInMemoryConfigurationFile(kConfigurationFileString);
    TEST_ASSERT(2 == configurationData.Sections().size());

    auto buildResult = FilesystemDirectorBuilder::BuildFromConfigurationData(configurationData);
    TEST_ASSERT(true == buildResult.has_value());

    FilesystemDirector director = std::move(buildResult.value());
    TEST_ASSERT(2 == director.CountOfRules());

    const FilesystemRule* excludeRule = director.FindRuleByName(L"\u6392\u9664QQ\u62fc\u97f3");
    TEST_ASSERT(nullptr != excludeRule);
    TEST_ASSERT(true == excludeRule->IsExcludeRule());

    TEST_ASSERT(
        director.GetInstructionForFileOperation(
            L"C:\\Users\\TestUser\\AppData\\Roaming\\Tencent\\QQPinyin\\User Data\\QQ.dat",
            FileAccessMode::ReadWrite(),
            CreateDisposition::OpenExistingFile()) ==
        FileOperationInstruction::NoRedirectionOrInterception());
  }
} // namespace PathwinderTest
