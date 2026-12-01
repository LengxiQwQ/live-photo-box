using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;
using Xunit;

namespace LivePhotoBox.Core.Tests.Protocols;

// ==================== Merged from CleanerBoundaryArchitectureTests.cs ====================

public class CleanerBoundaryArchitectureTests
{
    [Fact]
    public void NativeCleanService_IsInternal_NotPublic()
    {
        var type = typeof(NativeCleanService);
        Assert.False(type.IsPublic, "NativeCleanService must not be public.");
        Assert.True(type.IsNotPublic, "NativeCleanService must be internal.");
    }

    [Fact]
    public void NativeCleanService_HasNoPublicConstructorsOrMethods()
    {
        var type = typeof(NativeCleanService);
        var publicMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        var publicCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);

        Assert.Empty(publicMethods);
        Assert.Empty(publicCtors);
    }

    [Fact]
    public void NativeMethods_IsInternal_NotPublic()
    {
        var type = typeof(NativeMethods);
        Assert.False(type.IsPublic, "NativeMethods must not be public.");
        Assert.True(type.IsNotPublic, "NativeMethods must be internal.");
    }

    [Fact]
    public void NativeMethods_HasNoLegacyUnplannedCleanPInvoke()
    {
        var type = typeof(NativeMethods);
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
        
        var legacyCleanMethod = methods.FirstOrDefault(m => m.Name.Equals("CleanSourceProtocol", StringComparison.OrdinalIgnoreCase) ||
                                                           m.Name.Equals("lpb_clean_source_protocol", StringComparison.OrdinalIgnoreCase));
        Assert.Null(legacyCleanMethod);
    }

    [Fact]
    public void PublicApi_DoesNotExpose_NativeCleanupStructs()
    {
        var coreAssembly = typeof(SourceProtocolCleaner).Assembly;
        var publicTypes = coreAssembly.GetExportedTypes();

        foreach (var pubType in publicTypes)
        {
            var methods = pubType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            foreach (var method in methods)
            {
                Assert.False(method.ReturnType.Name.Contains("NativeCleanupAction"), 
                    $"{pubType.FullName}.{method.Name} exposes NativeCleanupAction as return type.");
                Assert.False(method.ReturnType.Name.Contains("NativeCleanupArtifactBinding"), 
                    $"{pubType.FullName}.{method.Name} exposes NativeCleanupArtifactBinding as return type.");

                foreach (var param in method.GetParameters())
                {
                    Assert.False(param.ParameterType.Name.Contains("NativeCleanupAction"), 
                        $"{pubType.FullName}.{method.Name} exposes NativeCleanupAction as parameter {param.Name}.");
                    Assert.False(param.ParameterType.Name.Contains("NativeCleanupArtifactBinding"), 
                        $"{pubType.FullName}.{method.Name} exposes NativeCleanupArtifactBinding as parameter {param.Name}.");
                }
            }
        }
    }

    [Fact]
    public void SourceProtocolCleaner_HasNoPublicTestSeams()
    {
        var type = typeof(SourceProtocolCleaner);

        // Check public constructors: only optional ISourceInspector allowed
        var publicCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        foreach (var ctor in publicCtors)
        {
            var parameters = ctor.GetParameters();
            foreach (var param in parameters)
            {
                Assert.True(
                    param.ParameterType == typeof(ISourceInspector) || param.ParameterType == typeof(object),
                    $"Public constructor has unexpected parameter '{param.Name}' of type {param.ParameterType.FullName}");
            }
        }

        // Check public properties and events: no test seams exposed publicly
        var publicProps = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        foreach (var prop in publicProps)
        {
            Assert.DoesNotContain("Hook", prop.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Test", prop.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Seam", prop.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Invoker", prop.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Staging", prop.Name, StringComparison.OrdinalIgnoreCase);
        }

        var publicEvents = type.GetEvents(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        Assert.Empty(publicEvents);
    }

    [Fact]
    public void Only_SourceProtocolCleaner_References_NativeCleanService()
    {
        var coreAssembly = typeof(SourceProtocolCleaner).Assembly;
        var allTypes = coreAssembly.GetTypes();

        foreach (var type in allTypes)
        {
            if (IsCleanerOrService(type))
            {
                continue;
            }

            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            foreach (var method in methods)
            {
                var referencedTypes = GetReferencedTypesInMethod(method);
                foreach (var refType in referencedTypes)
                {
                    Assert.False(
                        refType == typeof(NativeCleanService) || refType.DeclaringType == typeof(NativeCleanService),
                        $"Type '{type.FullName}' in method '{method.Name}' illegally calls or references NativeCleanService.");
                }
            }
        }
    }

    private static bool IsCleanerOrService(Type type)
    {
        if (type == typeof(NativeCleanService) || type == typeof(SourceProtocolCleaner))
            return true;
        if (type.DeclaringType != null && IsCleanerOrService(type.DeclaringType))
            return true;
        if (type.FullName != null && 
            (type.FullName.StartsWith("LivePhotoBox.Interop.NativeCleanService") ||
             type.FullName.StartsWith("LivePhotoBox.Protocols.Cleaning.SourceProtocolCleaner")))
            return true;
        return false;
    }

    [Fact]
    public void TargetedPostCleanVerifier_HasNoBinaryParsingMethods()
    {
        var type = typeof(TargetedPostCleanVerifier);
        var methods = type.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.DeclaredOnly);
        
        var forbiddenNames = new[] 
        { 
            "CheckQuickTime", "CheckXmpProperty", "ParseXmp", 
            "ParseMakerNote", "ParseApple", "ParseGoogle", "ParseSamsung"
        };
        
        foreach (var method in methods)
        {
            foreach (var forbidden in forbiddenNames)
            {
                Assert.False(
                    method.Name.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"TargetedPostCleanVerifier still contains C# protocol truth method '{method.Name}'. "
                    + "Post-clean verification must delegate to ISourceInspector (Native).");
            }
        }
    }

    [Fact]
    public void TargetedPostCleanVerifier_VerifyMethod_DoesNotUseBinaryParsing()
    {
        var type = typeof(TargetedPostCleanVerifier);
        var methods = type.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.DeclaredOnly);
        
        // Protocol-truth binary types that must NOT appear in TargetedPostCleanVerifier
        var forbiddenTypes = new Type[]
        {
            typeof(System.Buffers.Binary.BinaryPrimitives),
            typeof(System.Xml.Linq.XDocument),
            typeof(System.Xml.Linq.XNamespace),
        };
        
        foreach (var method in methods)
        {
            var referencedTypes = GetReferencedTypesInMethod(method).ToList();
            foreach (var forbidden in forbiddenTypes)
            {
                Assert.False(
                    referencedTypes.Contains(forbidden),
                    $"TargetedPostCleanVerifier.{method.Name} references {forbidden.FullName}. "
                    + "This indicates C# binary/XML parsing for protocol truth. "
                    + "Post-clean protocol verification must use ISourceInspector (Native).");
            }
        }
    }

    [Fact]
    public void MetadataPreservationVerifier_HeifLocation_DoesNotUseHeifBoxParserFallback()
    {
        var type = typeof(MetadataPreservationVerifier);
        var methodsToCheck = new[] { "TryLocateHeicExifItem", "TryLocateHeicXmpItem" };
        
        // Get HeifBoxParser type - it's internal so use assembly lookup
        var coreAssembly = typeof(MetadataPreservationVerifier).Assembly;
        var heifBoxParserType = coreAssembly.GetType("LivePhotoBox.Services.Protocols.HeifBoxParser", throwOnError: false);
        if (heifBoxParserType == null)
        {
            // If HeifBoxParser was removed entirely, test trivially passes
            return;
        }
        
        foreach (var methodName in methodsToCheck)
        {
            var method = type.GetMethod(methodName,
                BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(method);
            
            var referencedTypes = GetReferencedTypesInMethod(method).ToList();
            Assert.False(
                referencedTypes.Contains(heifBoxParserType),
                $"MetadataPreservationVerifier.{methodName} still references HeifBoxParser. "
                + "This is a silent C# fallback that violates Native Data Plane authority. "
                + "TryLocateHeicExifItem/XmpItem must use NativeHeifBoxParser only (fail closed on failure).");
        }
    }

    [Fact]
    public void HeifBoxParser_IsUsedOnlyInKnownLegacyTargetWriters()
    {
        var coreAssembly = typeof(SourceProtocolCleaner).Assembly;
        var heifBoxParserType = coreAssembly.GetType("LivePhotoBox.Services.Protocols.HeifBoxParser", throwOnError: false);
        if (heifBoxParserType == null) return; // If removed, test passes
        
        var allTypes = coreAssembly.GetTypes();
        
        // HeifAuxImageWriter has been removed from production; assert it does not reappear.
        Assert.Null(coreAssembly.GetType("LivePhotoBox.Services.Protocols.HeifAuxImageWriter", throwOnError: false));

        // Only these pre-existing P9 Target Writers are allowed to use HeifBoxParser
        var allowedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LivePhotoBox.Services.Protocols.AppleMakerNoteWriter",
            "LivePhotoBox.Services.Protocols.HeifBoxParser",
        };
        
        foreach (var type in allTypes)
        {
            if (allowedUsers.Contains(type.FullName ?? "")) continue;
            if (type.FullName != null && type.FullName.StartsWith("LivePhotoBox.Services.Protocols.AppleMakerNoteWriter+")) continue;
            
            var methods = type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.DeclaredOnly);
            
            foreach (var method in methods)
            {
                var referencedTypes = GetReferencedTypesInMethod(method);
                Assert.False(
                    referencedTypes.Contains(heifBoxParserType),
                    $"Type '{type.FullName}' method '{method.Name}' uses HeifBoxParser. "
                    + "HeifBoxParser is restricted to AppleMakerNoteWriter. "
                    + "New preservation/verification/pipeline code must use NativeHeifBoxParser instead.");
            }
        }
    }

    [Fact]
    public void NeutralMediaService_GainMapReassembly_UsesNativeMediaService()
    {
        var neutralType = typeof(NeutralMediaService);
        var nativeMediaServiceType = typeof(NativeMediaService);
        
        // Find the private TryReassembleJpegGainMapAsync (or legacy ReassembleJpegGainMapAsync) method
        var reassembleMethod = neutralType.GetMethod(
            "TryReassembleJpegGainMapAsync",
            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
            ?? neutralType.GetMethod(
                "ReassembleJpegGainMapAsync",
                BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
        Assert.NotNull(reassembleMethod);
        
        var referencedTypes = GetReferencedTypesInMethod(reassembleMethod).ToList();
        Assert.True(
            referencedTypes.Contains(nativeMediaServiceType),
            $"NeutralMediaService.{reassembleMethod.Name} must call NativeMediaService for GainMap reassembly. "
            + "Raw C# byte-append (FileStream.CopyToAsync) is not acceptable as the production GainMap join path.");
        var referencedMembers = GetReferencedMembersInMethod(reassembleMethod).ToList();
        Assert.DoesNotContain(referencedMembers, m =>
            m.DeclaringType == typeof(System.IO.Stream) &&
            m.Name is nameof(System.IO.Stream.CopyTo) or nameof(System.IO.Stream.CopyToAsync));
    }

    [Fact]
    public void MetadataPreservationVerifier_HasNoBinaryParserMethods()
    {
        var forbiddenNames = new[]
        {
            "ParseTiff", "ParseIfd", "ExtractTiff", "ExtractJpegTiff", "ExtractHeicTiff",
            "ExtractIcc", "ExtractJpegIcc", "ExtractHeicIcc", "ExtractXmp",
            "ExtractNonTargetXmpProperties", "ParseAppleMakerNote", "ExtractHeicAuxRelationSnapshot",
            "ExtractMdatPayloadSha256", "ExtractMdatPayloadSha256Async", "ParseSequentialBoxes",
            "ExtractHeicPrimaryItemSha256", "ExtractExtendedXmpSha256", "ExtractFirstMdatPayload",
            "ExtractHeicPrimaryItemId", "ExtractHeicItemPayload", "ExtractHeicAuxlItemId",
            "ExtractHeicAuxlItemSha256"
        };

        var type = typeof(MetadataPreservationVerifier);
        var allMethods = type.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance |
            BindingFlags.DeclaredOnly);

        foreach (var m in allMethods)
        {
            Assert.DoesNotContain(m.Name, forbiddenNames);
        }
    }

    [Fact]
    public void MetadataPreservationVerifier_DoesNotUseBinaryPrimitives_InProductionMethods()
    {
        var type = typeof(MetadataPreservationVerifier);
        var allMethods = type.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance |
            BindingFlags.DeclaredOnly);

        var forbiddenTypeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Buffers.Binary.BinaryPrimitives",
            "System.Xml.Linq.XDocument",
            "System.Xml.Linq.XNamespace",
            "System.Xml.Linq.XElement"
        };

        foreach (var method in allMethods)
        {
            var referencedTypes = GetReferencedTypesInMethod(method).ToList();
            foreach (var refType in referencedTypes)
            {
                Assert.False(
                    forbiddenTypeNames.Contains(refType.FullName ?? ""),
                    $"MetadataPreservationVerifier.{method.Name} references {refType.FullName}, violating C# binary parser ban.");
            }
        }
    }

    [Fact]
    public void MetadataPreservationVerifier_CallsNativeMediaService_ForObservation()
    {
        var type = typeof(MetadataPreservationVerifier);
        var captureMethod = type.GetMethod("CaptureBaselineAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(captureMethod);

        // Traverse same-type helpers in CaptureBaselineAsync's call graph (e.g. TryCaptureBaselineAsync).
        var visited = new HashSet<MethodInfo>();
        var queue = new Queue<MethodInfo>();
        var referencedTypes = new HashSet<Type>();
        visited.Add(captureMethod);
        queue.Enqueue(captureMethod);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var t in GetReferencedTypesInMethod(current))
                referencedTypes.Add(t);
            foreach (var member in GetReferencedMembersInMethod(current))
            {
                if (member is MethodInfo next && next.DeclaringType == type && visited.Add(next))
                    queue.Enqueue(next);
            }
        }

        Assert.True(
            referencedTypes.Contains(typeof(NativeMediaService)),
            "MetadataPreservationVerifier.CaptureBaselineAsync must reference NativeMediaService in its call graph.");
    }

    [Fact]
    public void MetadataPreservationVerifier_DoesNotReadFileBytes_ForParsing()
    {
        var type = typeof(MetadataPreservationVerifier);
        var methodsToCheck = new[]
        {
            type.GetMethod("CaptureBaselineAsync", BindingFlags.Public | BindingFlags.Static),
            type.GetMethod("VerifyAgainstBaselineAsync", BindingFlags.Public | BindingFlags.Static),
            type.GetMethod("VerifyAsync", BindingFlags.Public | BindingFlags.Static)
        };

        foreach (var method in methodsToCheck)
        {
            Assert.NotNull(method);
            var members = GetReferencedMembersInMethod(method).ToList();
            foreach (var member in members)
            {
                if (member.DeclaringType == typeof(System.IO.File))
                {
                    Assert.False(
                        member.Name is nameof(System.IO.File.ReadAllBytes) or nameof(System.IO.File.ReadAllBytesAsync),
                        $"MetadataPreservationVerifier.{method.Name} calls File.{member.Name}. Media bytes must not be read into C# memory for parsing.");
                }
            }
        }
    }

    [Fact]
    public void PreservationBaseline_DoesNotContainRawMediaBytes()
    {
        var type = typeof(PreservationBaseline);
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        foreach (var f in fields)
        {
            if (f.FieldType == typeof(byte[]))
            {
                Assert.False(
                    f.Name.EndsWith("Bytes", StringComparison.OrdinalIgnoreCase) ||
                    f.Name.EndsWith("Bytes>k__BackingField", StringComparison.OrdinalIgnoreCase),
                    $"PreservationBaseline has byte[] field {f.Name}. Raw media byte arrays must not be in preservation baseline.");
            }
        }

        foreach (var p in props)
        {
            if (p.PropertyType == typeof(byte[]))
            {
                Assert.False(
                    p.Name.EndsWith("Bytes", StringComparison.OrdinalIgnoreCase),
                    $"PreservationBaseline has byte[] property {p.Name}. Raw media byte arrays must not be in preservation baseline.");
            }
        }
    }

    [Fact]
    public void MetadataPreservationVerifier_DoesNotCompareShas()
    {
        var type = typeof(MetadataPreservationVerifier);

        // 1. Must not have any helper method comparing SHAs (such as ShasEqual)
        var allMethods = type.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance |
            BindingFlags.DeclaredOnly);

        foreach (var m in allMethods)
        {
            Assert.DoesNotContain("Sha", m.Name, StringComparison.OrdinalIgnoreCase);
        }

        // 2. VerifyAgainstBaselineAsync must not access any Sha256 properties on PreservationObservation
        var verifyMethod = type.GetMethod("VerifyAgainstBaselineAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(verifyMethod);

        var referencedMembers = GetReferencedMembersInMethod(verifyMethod).ToList();
        foreach (var member in referencedMembers)
        {
            if (member.DeclaringType == typeof(PreservationObservation))
            {
                Assert.False(
                    member.Name.Contains("Sha256", StringComparison.OrdinalIgnoreCase),
                    $"MetadataPreservationVerifier.VerifyAgainstBaselineAsync accesses PreservationObservation.{member.Name}. "
                    + "All preservation comparison and verdict rules must live in Native (lpb_verify_preservation).");
            }
        }

        // 3. VerifyAgainstBaselineAsync must delegate to NativeMediaService.VerifyPreservation
        var referencedMethods = referencedMembers.OfType<MethodInfo>().ToList();
        var hasVerifyCall = referencedMethods.Any(m =>
            m.DeclaringType == typeof(NativeMediaService) &&
            m.Name == "VerifyPreservation");

        Assert.True(hasVerifyCall, "MetadataPreservationVerifier.VerifyAgainstBaselineAsync must call NativeMediaService.VerifyPreservation.");
    }

    private static IEnumerable<MemberInfo> GetReferencedMembersInMethod(MethodInfo method)
    {
        var asyncAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr != null)
        {
            var moveNext = asyncAttr.StateMachineType.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance);
            if (moveNext != null)
            {
                foreach (var m in GetReferencedMembersInMethod(moveNext))
                {
                    yield return m;
                }
            }
        }

        var body = method.GetMethodBody();
        if (body == null) yield break;

        var il = body.GetILAsByteArray();
        if (il == null || il.Length < 5) yield break;

        var module = method.Module;
        for (int i = 0; i <= il.Length - 5; i++)
        {
            byte op = il[i];
            bool isCall = (op == 0x28 || op == 0x6F || op == 0x73); // call, callvirt, newobj
            int tokenOffset = i + 1;

            if (!isCall && op == 0xFE && i <= il.Length - 6)
            {
                byte op2 = il[i + 1];
                if (op2 == 0x06 || op2 == 0x07) // ldftn, ldvirtftn
                {
                    isCall = true;
                    tokenOffset = i + 2;
                }
            }

            if (isCall)
            {
                int token = BitConverter.ToInt32(il, tokenOffset);
                MemberInfo? member = null;
                try
                {
                    member = module.ResolveMember(token);
                }
                catch
                {
                }

                if (member != null)
                {
                    yield return member;
                }
            }
        }
    }

    private static IEnumerable<Type> GetReferencedTypesInMethod(MethodInfo method)
    {
        var asyncAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr != null)
        {
            var moveNext = asyncAttr.StateMachineType.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance);
            if (moveNext != null)
            {
                foreach (var t in GetReferencedTypesInMethod(moveNext))
                {
                    yield return t;
                }
            }
        }

        var body = method.GetMethodBody();
        if (body == null) yield break;

        foreach (var local in body.LocalVariables)
        {
            yield return local.LocalType;
        }

        var il = body.GetILAsByteArray();
        if (il == null || il.Length < 5) yield break;

        var module = method.Module;
        for (int i = 0; i <= il.Length - 5; i++)
        {
            byte op = il[i];
            bool isCall = (op == 0x28 || op == 0x6F || op == 0x73); // call, callvirt, newobj
            int tokenOffset = i + 1;

            if (!isCall && op == 0xFE && i <= il.Length - 6)
            {
                byte op2 = il[i + 1];
                if (op2 == 0x06 || op2 == 0x07) // ldftn, ldvirtftn
                {
                    isCall = true;
                    tokenOffset = i + 2;
                }
            }

            if (isCall)
            {
                int token = BitConverter.ToInt32(il, tokenOffset);
                MemberInfo? member = null;
                try
                {
                    member = module.ResolveMember(token);
                }
                catch
                {
                    // token may not be a member or might be from another scope
                }

                if (member != null)
                {
                    if (member is MethodBase mb && mb.DeclaringType != null)
                    {
                        yield return mb.DeclaringType;
                    }
                    else if (member is Type t)
                    {
                        yield return t;
                    }
                    else if (member.DeclaringType != null)
                    {
                        yield return member.DeclaringType;
                    }
                }
            }
        }
    }
}

// ==================== Merged from CleanerAdversarialAuthorityTests.cs ====================

/// <summary>
/// P2 -> P3 adversarial authority tests (closeout requirement 8).
///
/// Every scenario must FAIL CLOSED: a forged Managed DTO, raw SourceMediaFacts,
/// a replayed / cross-context / stale-generation plan, or a replaced /
/// hard-linked filesystem object can never authorize or survive a destructive
/// mutation.  Foreign filesystem objects must never be modified or deleted.
/// </summary>
public sealed class CleanerAdversarialAuthorityTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static async Task<SourceMediaFacts> InspectOppoAsync()
    {
        var inspector = new SourceInspector();
        return await inspector.InspectAsync(ResolveSample("oppo.jpg"));
    }

    private static async Task<string> CopyOppoToWorkspaceAsync(IMediaWorkspace workspace, string prefix)
    {
        string target = workspace.AllocateFilePath(prefix, ".jpg");
        File.Copy(ResolveSample("oppo.jpg"), target, overwrite: true);
        return target;
    }

    private static async Task<CleanerException> ExpectCleanerExceptionAsync(Func<Task> action)
        => await Assert.ThrowsAsync<CleanerException>(async () => await action());

    [Fact]
    public async Task Adversarial_ForgedFakeCleanupPlan_NeverAuthorizesAnything()
    {
        // A forged Managed CleanupPlan (zero Native token) carries no
        // authority: claiming it must fail closed before any mutation.
        CleanupPlan fake = CleanupPlan.CreateFake();

        CleanerException ex = await ExpectCleanerExceptionAsync(() =>
        {
            using CleanupPlanAttempt attempt = fake.BeginCleanupAttempt();
            return Task.CompletedTask;
        });

        Assert.Equal(CleanerFailureCategory.NativeAuthorityViolation, ex.Category);
        Assert.Equal(CleanerFailureStage.Authorization, ex.Stage);
    }

    [Fact]
    public async Task Adversarial_RawSourceMediaFacts_CanNeverAuthorizeDestructiveClean()
    {
        // The raw Managed DTO cleanup entry point must remain permanently
        // fail-closed: facts + actions alone are never destructive authority.
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await InspectOppoAsync();
        string tempImage = await CopyOppoToWorkspaceAsync(workspace, "adv-rawfacts");
        string cleanedImage = workspace.AllocateFilePath("adv-rawfacts-out", ".jpg");

        var actions = facts.ConfirmedResidues!
            .Select(r => new PlannedCleanupAction
            {
                ResidueId = r.Id,
                OwnerProtocol = facts.Protocol,
                ArtifactRole = r.ArtifactRole,
                StructureKind = r.StructureKind,
                Selector = r.Selector,
                RemovalMode = r.RemovalMode,
                IsMandatory = true,
                ExpectedSemantic = r.ExpectedSemantic ?? "",
                ExpectedFingerprint = r.ExpectedFingerprint
            })
            .ToList();

        ExtractionException ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            LegacyDtoCleanHelper.CleanSourceProtocolAsync(facts, actions, tempImage, null, cleanedImage, null));

        Assert.Equal(ExtractionFailureCategory.AuthorityViolation, ex.Category);
        Assert.False(File.Exists(cleanedImage), "Raw DTO cleanup must not publish outputs without Native authority.");
    }

    [Fact]
    public async Task Adversarial_CleanupPlanReplay_AfterConsume_FailsClosed()
    {
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await InspectOppoAsync();
        string tempImage = await CopyOppoToWorkspaceAsync(workspace, "adv-replay");
        string cleanedImage = workspace.AllocateFilePath("adv-replay-out", ".jpg");

        using var context = TestNativeContext.Create();
        using var plan = await TestCleanerPlans.IssueAsync(context, facts, tempImage, null, null);

        // First consume through the authorized Native path.
        using (CleanupPlanAttempt attempt = plan.BeginCleanupAttempt())
        {
            IReadOnlyList<RemovedProtocolFact> removed =
                await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                    attempt, tempImage, null, null, cleanedImage, null, CancellationToken.None);
            Assert.NotEmpty(removed);
        }

        // Replaying the consumed plan must fail closed.
        CleanerException ex = await ExpectCleanerExceptionAsync(() =>
        {
            using CleanupPlanAttempt replay = plan.BeginCleanupAttempt();
            return Task.CompletedTask;
        });
        Assert.Equal(CleanerFailureCategory.CleanupAuthorizationMissing, ex.Category);
        Assert.Equal(CleanerFailureStage.Authorization, ex.Stage);
    }

    [Fact]
    public async Task Adversarial_CleanupPlanDoubleClaim_FailsClosed()
    {
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await InspectOppoAsync();
        string tempImage = await CopyOppoToWorkspaceAsync(workspace, "adv-doubleclaim");

        using var context = TestNativeContext.Create();
        using var plan = await TestCleanerPlans.IssueAsync(context, facts, tempImage, null, null);

        using (CleanupPlanAttempt first = plan.BeginCleanupAttempt())
        {
            // A second claim of the same single-use plan must be rejected.
            CleanerException ex = await ExpectCleanerExceptionAsync(() =>
            {
                using CleanupPlanAttempt second = plan.BeginCleanupAttempt();
                return Task.CompletedTask;
            });
            Assert.Equal(CleanerFailureCategory.CleanupAuthorizationMissing, ex.Category);
            Assert.Equal(CleanerFailureStage.Authorization, ex.Stage);
        }
    }

    [Fact]
    public async Task Adversarial_CleanupPlanCrossContext_Rejected()
    {
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await InspectOppoAsync();
        string tempImage = await CopyOppoToWorkspaceAsync(workspace, "adv-crossctx");
        string cleanedImage = workspace.AllocateFilePath("adv-crossctx-out", ".jpg");

        using var contextA = TestNativeContext.Create();
        using var plan = await TestCleanerPlans.IssueAsync(contextA, facts, tempImage, null, null);

        // A plan issued by context A can never be claimed through context B:
        // the opaque handle is bound to the issuing Native context.
        using var contextB = TestNativeContext.Create();
        using var foreignAttempt = CleanupPlan.CreateForTests(contextB.Handle, plan.NativeHandle, plan.Generation, TestHarnessCleanupNativeBackend.Instance);

        CleanerException ex = await ExpectCleanerExceptionAsync(() =>
        {
            using CleanupPlanAttempt attempt = foreignAttempt.BeginCleanupAttempt();
            return Task.CompletedTask;
        });

        Assert.Equal(CleanerFailureCategory.NativeAuthorityViolation, ex.Category);
        Assert.Equal(CleanerFailureStage.Authorization, ex.Stage);
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Adversarial_CleanupPlanStaleGeneration_Rejected()
    {
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await InspectOppoAsync();
        string tempImage = await CopyOppoToWorkspaceAsync(workspace, "adv-stalegen");

        using var context = TestNativeContext.Create();
        using var plan = await TestCleanerPlans.IssueAsync(context, facts, tempImage, null, null);

        // A stale generation token must be rejected by the Native state machine.
        using var stalePlan = CleanupPlan.CreateForTests(context.Handle, plan.NativeHandle, plan.Generation + 1, TestHarnessCleanupNativeBackend.Instance);

        CleanerException ex = await ExpectCleanerExceptionAsync(() =>
        {
            using CleanupPlanAttempt attempt = stalePlan.BeginCleanupAttempt();
            return Task.CompletedTask;
        });

        Assert.Equal(CleanerFailureCategory.NativeAuthorityViolation, ex.Category);
        Assert.Equal(CleanerFailureStage.Authorization, ex.Stage);
    }

    [Fact]
    public async Task Adversarial_SamePathSameSha_DifferentFileId_RejectedBeforeMutation()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        Assert.NotNull(bundle.CleanupPlan);
        using CleanupPlan plan = bundle.CleanupPlan!;
        string extractedImage = bundle.PrimaryImage.Path;
        string cleanedImage = outputFixture.AllocateFilePath("adv-fileid-out", ".jpg");
        string savedOriginal = outputFixture.AllocateFilePath("adv-fileid-saved", ".jpg");

        // Replace the extracted artifact with a byte-identical foreign object at
        // the same path: same SHA, same length, different FileId. The production
        // plan authorized the original object; the replacement must fail closed.
        File.Move(extractedImage, savedOriginal);
        File.Copy(savedOriginal, extractedImage);

        try
        {
            using CleanupPlanAttempt attempt = plan.BeginCleanupAttempt();
            CleanerException ex = await ExpectCleanerExceptionAsync(() =>
                NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                    attempt, extractedImage, bundle.MotionVideo?.Path, null, cleanedImage, null, CancellationToken.None));

            Assert.Equal(CleanerFailureCategory.NativeAuthorityViolation, ex.Category);
            Assert.Equal(CleanerFailureStage.Authorization, ex.Stage);
            Assert.Contains("[ObjectIdentity]", ex.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(cleanedImage), "No output may be produced when the input object was replaced.");
        }
        finally
        {
            if (File.Exists(savedOriginal))
            {
                if (File.Exists(extractedImage)) File.Delete(extractedImage);
                File.Move(savedOriginal, extractedImage);
            }
        }
    }

    [Fact]
    public async Task Adversarial_HardlinkedArtifact_RejectedBeforeMutation()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        Assert.NotNull(bundle.CleanupPlan);
        using CleanupPlan plan = bundle.CleanupPlan!;
        string extractedImage = bundle.PrimaryImage.Path;
        string cleanedImage = outputFixture.AllocateFilePath("adv-hardlink-out", ".jpg");

        // A second hardlink raises the link count; the production plan authorizes
        // the single-link object it captured and must refuse the aliased object.
        string linkPath = Path.Combine(outputFixture.RootDirectory, "adv-hardlink-alias.jpg");
        Assert.True(
            CreateHardLink(linkPath, extractedImage, out int win32Error),
            $"CreateHardLinkW failed with Win32 error {win32Error}.");

        try
        {
            using CleanupPlanAttempt attempt = plan.BeginCleanupAttempt();
            CleanerException ex = await ExpectCleanerExceptionAsync(() =>
                NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                    attempt, extractedImage, bundle.MotionVideo?.Path, null, cleanedImage, null, CancellationToken.None));

            Assert.Equal(CleanerFailureCategory.NativeAuthorityViolation, ex.Category);
            Assert.Equal(CleanerFailureStage.Authorization, ex.Stage);
            Assert.Contains("[ObjectIdentity]", ex.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(cleanedImage));
        }
        finally
        {
            if (File.Exists(linkPath)) File.Delete(linkPath);
        }
    }

    [Fact]
    public async Task Adversarial_PublishedOutputReplacedByForeignObject_RollbackRefusesToDelete()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var cleaner = new SourceProtocolCleaner();

        SourceMediaFacts facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        byte[] foreignBytes = [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01];
        string? foreignPath = null;

        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
            {
                // A foreign object takes over the published pathname before
                // the transaction can finish; rollback must not delete it.
                foreignPath = Directory.GetFiles(workspace.RootDirectory, "clean-img*").Single();
                File.Delete(foreignPath);
                File.WriteAllBytes(foreignPath, foreignBytes);
                throw new IOException("Simulated video publish failure after foreign replacement.");
            }
            return Task.CompletedTask;
        };

        ProtocolCleanResult result = await cleaner.CleanAsync(
            new ProtocolCleanRequest { ExtractedBundle = extracted, CleanupPlan = cleanupPlan },
            workspace);

        Assert.False(result.Success);
        // P3 now still owns an exact handle to A after publish. It can remove
        // A even though B took over the pathname, so rollback is truthful and
        // complete rather than conservatively failed; B must remain untouched.
        Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
        Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);

        // The foreign object at the original pathname is untouched.
        Assert.NotNull(foreignPath);
        Assert.True(File.Exists(foreignPath));
        Assert.Equal(foreignBytes, File.ReadAllBytes(foreignPath));
    }

    [Fact]
    public async Task Adversarial_StagingForeignChildInjected_RollbackLeavesItAndRecordsFailure()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var cleaner = new SourceProtocolCleaner();

        SourceMediaFacts facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        using var cts = new CancellationTokenSource();
        string? foreignChildPath = null;

        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "ImageStaged")
            {
                // Inject a foreign child into this transaction's staging
                // directory; rollback must never recursively delete it.
                string stagingDir = Directory.GetDirectories(workspace.RootDirectory, "staging_*").Single();
                foreignChildPath = Path.Combine(stagingDir, "foreign-child.bin");
                File.WriteAllBytes(foreignChildPath, [0x11, 0x22, 0x33]);
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };

        CleanerException ex = await ExpectCleanerExceptionAsync(() =>
            cleaner.CleanAsync(
                new ProtocolCleanRequest { ExtractedBundle = extracted, CleanupPlan = cleanupPlan },
                workspace,
                cts.Token));

        Assert.Equal(CleanerFailureCategory.RollbackFailed, ex.Category);
        Assert.Equal(CleanerFailureStage.Rollback, ex.Stage);

        // The injected foreign child survives, and the staging directory is
        // left in place rather than recursively deleted.
        Assert.NotNull(foreignChildPath);
        Assert.True(File.Exists(foreignChildPath));
        Assert.Equal(workspace.RootDirectory, Path.GetDirectoryName(Directory.GetDirectories(workspace.RootDirectory, "staging_*").Single()) ?? workspace.RootDirectory);
        Assert.True(Directory.Exists(Path.GetDirectoryName(foreignChildPath)));
    }

    [Fact]
    public async Task Adversarial_ProductionNativeAppleStrip_WithoutCleanupAuthority_FailsClosed()
    {
        // The production Native build gates in-place Apple MakerNote mutation
        // behind an active cleanup-plan authority.  A direct P/Invoke against
        // the production DLL with no plan must fail closed (the harness build
        // keeps the raw behavior for contract tests only).
        byte[] heic = File.ReadAllBytes(ResolveSample("苹果双文件.HEIC"));
        using var context = NativeContext.Create();

        unsafe
        {
            fixed (byte* pData = heic)
            {
                NativeResult result = LpbAppleStripLivePhotoEntries(context.Handle, pData, (nuint)heic.Length);
                Assert.Equal(NativeResult.AuthorityViolation, result);
            }
        }

        string? error = context.GetLastError();
        Assert.NotNull(error);
        Assert.Contains("authority", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Adversarial_ProductionNativeAppleHeicInjection_WithoutCleanupAuthority_FailsClosed()
    {
        // The raw HEIC MakerNote writer is a production destructive primitive.
        // TestHarness exercises the same source with test-only semantics, but a
        // direct production-DLL call must always require cleanup-plan authority.
        byte[] heic = File.ReadAllBytes(ResolveSample("苹果双文件.HEIC"));
        byte[] makerNote = System.Text.Encoding.ASCII.GetBytes("Apple iOS\0");
        byte[] output = new byte[heic.Length + makerNote.Length + 1024];
        using var context = NativeContext.Create();

        unsafe
        {
            fixed (byte* pHeic = heic)
            fixed (byte* pMakerNote = makerNote)
            fixed (byte* pOutput = output)
            {
                NativeResult result = LpbAppleInjectMakerNoteHeic(
                    context.Handle, pHeic, (nuint)heic.Length,
                    pMakerNote, (nuint)makerNote.Length,
                    pOutput, (nuint)output.Length, out _);
                Assert.Equal(NativeResult.AuthorityViolation, result);
            }
        }

        string? error = context.GetLastError();
        Assert.NotNull(error);
        Assert.Contains("authority", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Adversarial_ProductionNativeSefTrailer_WithoutCleanupAuthority_FailsClosed()
    {
        // The production DLL also gates SEF trailer construction (a live-photo
        // byte rewrite) behind an active cleanup-plan authority.
        byte[] video = [0x00, 0x00, 0x00, 0x10, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                        (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0x00, 0x00, 0x00, 0x00];
        byte[] output = new byte[video.Length + 256];
        using var context = NativeContext.Create();

        unsafe
        {
            fixed (byte* pVideo = video)
            fixed (byte* pOut = output)
            {
                nuint written = 0;
                NativeResult result = LpbSamsungSefBuildTrailer(
                    context.Handle, pVideo, (nuint)video.Length, 0, 0, pOut, (nuint)output.Length, out written);
                Assert.Equal(NativeResult.AuthorityViolation, result);
            }
        }

        string? error = context.GetLastError();
        Assert.NotNull(error);
        Assert.Contains("authority", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Adversarial_ProductionNativeJpegInjectXmp_WithoutCleanupAuthority_FailsClosed()
    {
        // lpb_jpeg_inject_xmp is used inside plan-authorized cleaning; the
        // production gate must reject any direct call without that authority.
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x08, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0xFF, 0xD9];
        byte[] xmp = System.Text.Encoding.UTF8.GetBytes("<x:xmpmeta/>");
        byte[] output = new byte[jpeg.Length + xmp.Length + 512];
        using var context = NativeContext.Create();

        unsafe
        {
            fixed (byte* pIn = jpeg)
            fixed (byte* pXmp = xmp)
            fixed (byte* pOut = output)
            {
                nuint written = 0;
                NativeResult result = LpbJpegInjectXmp(
                    context.Handle, pIn, (nuint)jpeg.Length, pXmp, (nuint)xmp.Length,
                    pOut, (nuint)output.Length, out written);
                Assert.Equal(NativeResult.AuthorityViolation, result);
            }
        }

        string? error = context.GetLastError();
        Assert.NotNull(error);
        Assert.Contains("authority", error, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    private static bool CreateHardLink(string link, string target, out int error)
    {
        bool result = CreateHardLinkW(link, target, nint.Zero);
        error = result ? 0 : Marshal.GetLastWin32Error();
        return result;
    }

    [DllImport("LivePhotoBox.Native", CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_apple_strip_live_photo_entries")]
    private static unsafe extern NativeResult LpbAppleStripLivePhotoEntries(nint context, byte* data, nuint dataSize);

    [DllImport("LivePhotoBox.Native", CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_apple_inject_makernote_heic")]
    private static unsafe extern NativeResult LpbAppleInjectMakerNoteHeic(
        nint context, byte* input, nuint inputSize, byte* makerNote, nuint makerNoteSize,
        byte* output, nuint outputSize, out nuint outWritten);

    [DllImport("LivePhotoBox.Native", CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_samsung_sef_build_trailer")]
    private static unsafe extern NativeResult LpbSamsungSefBuildTrailer(
        nint context, byte* videoData, nuint videoSize, int isHeic, ulong imageSize,
        byte* output, nuint outputSize, out nuint outWritten);

    [DllImport("LivePhotoBox.Native", CallingConvention = CallingConvention.Cdecl, EntryPoint = "lpb_jpeg_inject_xmp")]
    private static unsafe extern NativeResult LpbJpegInjectXmp(
        nint context, byte* input, nuint inputSize, byte* xmpXml, nuint xmpXmlSize,
        byte* output, nuint outputSize, out nuint outWritten);
}

// ==================== Merged from CleanerProductionTrustChainTests.cs ====================

/// <summary>
/// Exercises the REAL P2 -> P3 production trust chain end to end:
/// SourceInspector (Native extraction plan) -> SourceExtractor (Native
/// published artifacts, which itself issues the production cleanup plan via
/// CleanupPlan.IssueFrom before committing the extraction record) ->
/// production CleanSourceProtocolWithCleanupPlan.
///
/// These tests must NOT use the test-harness issuer: a green harness path is
/// not evidence that the production chain works (the production issuer once
/// self-deadlocked on plan_mutex while every harness test stayed green).
/// </summary>
[Collection("NativeCleanerSnapshotHook")]
public sealed class CleanerProductionTrustChainTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task ProductionChain_InspectorExtractor_CleanSucceeds_NoDeadlock()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);

        // The production extractor issues the cleanup plan from the Native
        // extraction record (CleanupPlan.IssueFrom -> lpb_issue_cleanup_plan)
        // BEFORE committing.  The historic implementation self-deadlocked on
        // plan_mutex there, so a successful extract with a non-null plan is
        // itself the deadlock regression: if the issuer deadlocks, ExtractAsync
        // never returns and this test times out via the run guard below.
        Task<ExtractedMediaBundle> extractTask = new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        Task completed = await Task.WhenAny(extractTask, Task.Delay(TimeSpan.FromSeconds(60)));
        Assert.True(
            ReferenceEquals(completed, extractTask),
            "Production extract/IssueFrom chain self-deadlocked (lpb_issue_cleanup_plan).");

        ExtractedMediaBundle bundle = await extractTask;
        Assert.NotNull(bundle.CleanupPlan);

        var cleaner = new SourceProtocolCleaner();
        ProtocolCleanResult result = await cleaner.CleanAsync(
            new ProtocolCleanRequest { ExtractedBundle = bundle, CleanupPlan = bundle.CleanupPlan },
            workspace);

        Assert.True(result.Success, $"Production clean failed: {result.ErrorMessage}");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task ProductionChain_ExternalIssueFrom_AfterExtract_FailsClosed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        Assert.NotNull(bundle.CleanupPlan);

        // The extraction record already handed its published artifacts to the
        // bundle's cleanup plan; a second issuance must be rejected.
        CleanerException replay = Assert.ThrowsAny<CleanerException>(() =>
            CleanupPlan.IssueFrom(inspected.ExtractionPlan));
        Assert.Equal(CleanerFailureCategory.CleanupAuthorizationMissing, replay.Category);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task ProductionChain_ConcurrentRawWriter_DuringProductionClean_FailsClosed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new LivePhotoBox.Core.Tests.Support.TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        Assert.NotNull(bundle.CleanupPlan);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();

        string cleanedPath = outputFixture.AllocateFilePath("clean-img", ".jpg");
        NativeResult? rawResult = null;
        using var borrowed = new ManualResetEventSlim(initialState: false);
        using var hookEntered = new ManualResetEventSlim(initialState: false);

        NativeCleanService.TestCleanerSnapshotHandleConfigurator = TestNativeHarness.ConfigureCleanerSnapshotHook;
        NativeCleanService.TestPostSnapshotHookContext = attempt.ContextLease.Handle;
        NativeCleanService.TestPostSnapshotHook = () =>
        {
            hookEntered.Set();
            // Thread B tries to borrow the capability window while Thread A is
            // inside a plan-authorized clean on the same context.  The raw
            // writer must fail closed: authority is bound to the clean thread.
            Task.Run(() =>
            {
                rawResult = InjectJpegXmpRaw(attempt.ContextLease.Handle);
                borrowed.Set();
            });
            borrowed.Wait();
        };

        try
        {
            var removed = await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null, cleanedPath, null);

            Assert.True(hookEntered.IsSet, "The post-snapshot hook must run inside the production clean.");
            Assert.NotNull(rawResult);
            Assert.Equal(NativeResult.AuthorityViolation, rawResult!.Value);
            Assert.NotEmpty(removed);
            Assert.True(File.Exists(cleanedPath));
        }
        finally
        {
            NativeCleanService.TestPostSnapshotHook = null;
            NativeCleanService.TestPostSnapshotHookContext = nint.Zero;
            NativeCleanService.TestCleanerSnapshotHandleConfigurator = null;
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task ProductionChain_PublishedDestinationReplacedBySameContentForeign_RollbackRefusesToDelete()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        Assert.NotNull(bundle.CleanupPlan);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;

        var cleaner = new SourceProtocolCleaner();
        string? foreignPath = null;
        string? sidePath = null;
        byte[]? foreignBytes = null;

        // The publish already moved the transaction's own object A to the
        // destination (its exact handle is RETAINED until the bundle commits).
        // A foreign process now (1) renames A away to a side path, (2) puts a
        // DIFFERENT object B holding the SAME bytes at the destination, and
        // (3) makes A UNDELETABLE (READONLY) so the retained-handle exact
        // cleanup cannot prove A's removal.  The rollback must then fall back
        // to exact-delete by path + identity — and REFUSE B, leaving the
        // same-content foreign object untouched (SHA is not ownership).
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
            {
                // The retained exact handle (access includes DELETE, share
                // READ|DELETE) only admits a FileShare.Read|Write|Delete
                // open, so read A's bytes through a maximal-share handle.
                foreignPath = Directory.GetFiles(workspace.RootDirectory, "clean-img*").Single();
                byte[] sameBytes;
                using (var readHandle = new FileStream(
                    foreignPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Write | FileShare.Delete))
                {
                    sameBytes = new byte[readHandle.Length];
                    readHandle.ReadExactly(sameBytes);
                }
                sidePath = foreignPath + ".lpb-owned-moved-away";
                foreignBytes = (byte[])sameBytes.Clone();
                File.Move(foreignPath, sidePath);
                File.WriteAllBytes(foreignPath, sameBytes);
                File.SetAttributes(sidePath, FileAttributes.ReadOnly);
                throw new IOException("Simulated publish failure after same-content foreign replacement.");
            }
            return Task.CompletedTask;
        };

        try
        {
            ProtocolCleanResult result = await cleaner.CleanAsync(
                new ProtocolCleanRequest { ExtractedBundle = bundle, CleanupPlan = cleanupPlan },
                workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
            Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
            Assert.Contains("through its retained handle", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);

            // The foreign object at the original pathname survives untouched
            // (byte-for-byte), even though its content equals the owned A.
            Assert.NotNull(foreignPath);
            Assert.True(File.Exists(foreignPath));
            Assert.NotNull(foreignBytes);
            Assert.Equal(foreignBytes, File.ReadAllBytes(foreignPath));
        }
        finally
        {
            // Remove the foreign object B and restore the owned object A to its
            // registered pathname with normal attributes so MediaWorkspace.Dispose
            // can verify and delete the exact registered object with proof.
            if (foreignPath != null && File.Exists(foreignPath))
            {
                File.Delete(foreignPath);
            }
            if (sidePath != null && File.Exists(sidePath))
            {
                File.SetAttributes(sidePath, FileAttributes.Normal);
                if (foreignPath != null)
                {
                    File.Move(sidePath, foreignPath);
                }
                else
                {
                    File.Delete(sidePath);
                }
            }
        }
    }

    [DllImport("LivePhotoBox.Native.dll", EntryPoint = "lpb_jpeg_inject_xmp", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe NativeResult JpegInjectXmp(
        nint context,
        byte* input,
        nuint inputSize,
        byte* xmpXml,
        nuint xmpXmlSize,
        byte* output,
        nuint outputSize,
        out nuint outWritten);

    /// <summary>Calls a production raw in-place JPEG destructive primitive.</summary>
    private static unsafe NativeResult InjectJpegXmpRaw(nint contextHandle)
    {
        byte[] input = [0xFF, 0xD8, 0xFF, 0xD9]; // minimal JPEG (SOI + EOI)
        byte[] xmp = System.Text.Encoding.UTF8.GetBytes("<x:xmpmeta/>");
        byte[] output = new byte[4096];
        fixed (byte* pInput = input)
        fixed (byte* pXmp = xmp)
        fixed (byte* pOutput = output)
        {
            return JpegInjectXmp(
                contextHandle,
                pInput,
                (nuint)input.Length,
                pXmp,
                (nuint)xmp.Length,
                pOutput,
                (nuint)output.Length,
                out _);
        }
    }
}


/// <summary>
/// The Native post-snapshot hook is a process-wide test seam.  Classes that
/// set it must not run in parallel with any other test: a parallel test's
/// clean invocation would observe the foreign hook and corrupt its own input
/// (or crash).  Serializing the two hook users closes that cross-test window.
/// </summary>
[CollectionDefinition("NativeCleanerSnapshotHook", DisableParallelization = true)]
public sealed class NativeCleanerSnapshotHookCollection;

// ==================== Merged from CleanerArtifactIdentityTests.cs ====================

public sealed class CleanerArtifactIdentityTests
{
    [Fact]
    public async Task CleanupSource_IdenticalByteReplacement_FailsBeforeDestructiveInvoker()
    {
        using var workspace = new TestFixtureWorkspace();
        byte[] bytes = [0xFF, 0xD8, 0x10, 0x20, 0xFF, 0xD9];
        string primaryPath = workspace.AllocateFilePath("primary", ".jpg");
        string cleanupPath = workspace.AllocateFilePath("cleanup-source", ".jpg");
        await File.WriteAllBytesAsync(primaryPath, bytes);
        await File.WriteAllBytesAsync(cleanupPath, bytes);

        WindowsFileIdentity extractedIdentity = WindowsFileIdentity.Capture(cleanupPath);
        string sha256 = Convert.ToHexString(SHA256.HashData(bytes));

        string replacementPath = workspace.AllocateFilePath("replacement", ".jpg");
        await File.WriteAllBytesAsync(replacementPath, bytes);
        File.Delete(cleanupPath);
        File.Move(replacementPath, cleanupPath);

        Assert.NotEqual(extractedIdentity, WindowsFileIdentity.Capture(cleanupPath));

        bool destructiveInvokerCalled = false;
        var cleaner = new SourceProtocolCleaner(
            cleanInvoker: (facts, actions, inputImage, inputVideo, outputImage, outputVideo, cancellationToken) =>
            {
                destructiveInvokerCalled = true;
                return Task.FromResult<IReadOnlyList<RemovedProtocolFact>>([]);
            });

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.SamsungMotionPhotoJpeg,
                PrimarySha256 = sha256,
                PrimaryImage = new ImageFacts
                {
                    IsPresent = true,
                    ByteOffset = 0,
                    ByteLength = bytes.Length,
                    Container = ImageContainer.Jpeg
                },
                PreservationCarriers =
                [
                    new PreservationCarrier
                    {
                        Kind = PreservationCarrierKind.SamsungSef,
                        SourceIndex = 0,
                        ArtifactRole = MediaArtifactKind.PrimaryImage,
                        StableIdentity = "samsung:sef:index",
                        Semantic = "SEF index",
                        OwnerIdentity = "primary:0",
                        Relationship = "SEFH/SEFT",
                        SourceOffset = 0,
                        SourceLength = bytes.Length,
                        SourceSha256 = sha256
                    }
                ]
            },
            PrimaryImage = new MediaArtifact
            {
                Path = primaryPath,
                Kind = MediaArtifactKind.PrimaryImage,
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = bytes.Length,
                Sha256 = sha256
            },
            CleanupSource = new MediaArtifact
            {
                Path = cleanupPath,
                Kind = MediaArtifactKind.SourceContainer,
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = bytes.Length,
                Sha256 = sha256,
                FileIdentity = extractedIdentity
            }
        };

        ProtocolCleanResult result = await cleaner.CleanAsync(
            new ProtocolCleanRequest { ExtractedBundle = bundle },
            workspace,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
        Assert.False(destructiveInvokerCalled);
    }
}

// ==================== Merged from CleanerNativeRegistryValidationTests.cs ====================

/// <summary>
/// The Native staged-output registry is an ownership boundary.  These tests
/// exercise its managed admission gate independently of the Native writer so
/// duplicate, shadow, and role-confused records cannot become cleanup or
/// publication authority.
/// </summary>
public sealed class CleanerNativeRegistryValidationTests
{
    [Fact]
    public void DuplicateRegistryPath_IsRejectedBeforeJournalAdmission()
    {
        using var workspace = new MediaWorkspace();
        string staging = System.IO.Path.Combine(workspace.RootDirectory, "staging-registry");
        string image = System.IO.Path.Combine(staging, "stage-img.jpg");
        var record = Record(MediaArtifactKind.PrimaryImage, image);

        Assert.Throws<CleanerException>(() => SourceProtocolCleaner.ValidateNativeStagedRegistry(
            new[] { record, record },
            staging,
            image,
            null,
            SourceProtocol.OppoLivePhoto,
            requireExpectedOutputs: true));
    }

    [Fact]
    public void ShadowPathOutsideStagingNamespace_IsRejected()
    {
        using var workspace = new MediaWorkspace();
        string staging = System.IO.Path.Combine(workspace.RootDirectory, "staging-registry");
        string image = System.IO.Path.Combine(staging, "stage-img.jpg");
        string shadow = System.IO.Path.Combine(workspace.RootDirectory, "shadow.jpg");

        Assert.Throws<CleanerException>(() => SourceProtocolCleaner.ValidateNativeStagedRegistry(
            new[] { Record(MediaArtifactKind.PrimaryImage, shadow) },
            staging,
            image,
            null,
            SourceProtocol.OppoLivePhoto,
            requireExpectedOutputs: false));
    }

    [Fact]
    public void ExpectedPathWithWrongRole_IsRejected()
    {
        using var workspace = new MediaWorkspace();
        string staging = System.IO.Path.Combine(workspace.RootDirectory, "staging-registry");
        string image = System.IO.Path.Combine(staging, "stage-img.jpg");

        Assert.Throws<CleanerException>(() => SourceProtocolCleaner.ValidateNativeStagedRegistry(
            new[] { Record(MediaArtifactKind.MotionVideo, image) },
            staging,
            image,
            null,
            SourceProtocol.OppoLivePhoto,
            requireExpectedOutputs: true));
    }

    [Fact]
    public void UnexpectedAuxiliaryRole_IsRejected()
    {
        using var workspace = new MediaWorkspace();
        string staging = System.IO.Path.Combine(workspace.RootDirectory, "staging-registry");
        string image = System.IO.Path.Combine(staging, "stage-img.jpg");
        string auxiliary = System.IO.Path.Combine(staging, "stage-aux.bin");

        Assert.Throws<CleanerException>(() => SourceProtocolCleaner.ValidateNativeStagedRegistry(
            new[] { Record(MediaArtifactKind.PrimaryImage, image), Record(MediaArtifactKind.GainMap, auxiliary) },
            staging,
            image,
            null,
            SourceProtocol.OppoLivePhoto,
            requireExpectedOutputs: true));
    }

    [Fact]
    public void ExactPrimaryAndVideoBindings_AreAccepted()
    {
        using var workspace = new MediaWorkspace();
        string staging = System.IO.Path.Combine(workspace.RootDirectory, "staging-registry");
        string image = System.IO.Path.Combine(staging, "stage-img.jpg");
        string video = System.IO.Path.Combine(staging, "stage-vid.mov");

        SourceProtocolCleaner.ValidateNativeStagedRegistry(
            new[]
            {
                Record(MediaArtifactKind.PrimaryImage, image),
                Record(MediaArtifactKind.MotionVideo, video)
            },
            staging,
            image,
            video,
            SourceProtocol.AppleLivePhoto,
            requireExpectedOutputs: true);
    }

    private static NativeCleanService.CleanStagedOutputRecord Record(
        MediaArtifactKind role,
        string path)
        => new(
            role,
            uint.MaxValue,
            VolumeSerial: 1,
            FileIndex: (ulong)role + 1,
            FileSize: 1,
            LinkCount: 1,
            FinalPath: path);
}
