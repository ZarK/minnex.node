import CryptoKit
import Foundation

// Thin C-ABI fast-path over Apple CryptoKit ML-KEM-768 and ML-DSA-65 (macOS 26+).
// Loaded dynamically at runtime via NativeLibrary.TryLoad; Minnex.Node.Host falls
// back seamlessly to pure-managed C# FIPS 203/204 when absent or on macOS < 26.

private let mlKem768EkBytes: Int32 = 1184
private let mlKem768CtBytes: Int32 = 1088
private let mlKem768SsBytes: Int32 = 32
private let mlKem768SeedBytes: Int32 = 64
private let mlKem768IcrBytes: Int32 = 96
private let mlDsa65PkBytes: Int32 = 1952
private let mlDsa65SigBytes: Int32 = 3309

/// FIPS 203 Section 7.2 encapsulation key modulus check: every 12-bit coefficient must be < q = 3329.
private func isValidMlKem768EkModulus(_ ekPtr: UnsafePointer<UInt8>) -> Bool {
    var invalidMask: UInt32 = 0
    // 384 * 3 = 1152 bytes encode 768 12-bit coefficients in 3-byte pairs.
    var offset = 0
    while offset < 1152 {
        let b0 = UInt32(ekPtr[offset])
        let b1 = UInt32(ekPtr[offset + 1])
        let b2 = UInt32(ekPtr[offset + 2])
        let c0 = b0 | ((b1 & 0x0F) << 8)
        let c1 = (b1 >> 4) | (b2 << 4)
        // If c >= 3329, (3328 - c) underflows with high bit set.
        invalidMask |= (3328 &- c0) | (3328 &- c1)
        offset += 3
    }
    return (invalidMask & 0x8000_0000) == 0
}

@_cdecl("minnex_apple_pqc_available")
public func minnex_apple_pqc_available() -> Int32 {
    if #available(macOS 26.0, *) {
        return 1
    }
    return 0
}

@_cdecl("minnex_apple_mlkem768_encaps")
public func minnex_apple_mlkem768_encaps(
    _ ekPtr: UnsafePointer<UInt8>?,
    _ ekLen: Int32,
    _ ctOut: UnsafeMutablePointer<UInt8>?,
    _ ctLen: Int32,
    _ ssOut: UnsafeMutablePointer<UInt8>?,
    _ ssLen: Int32
) -> Int32 {
    guard #available(macOS 26.0, *) else { return -1 }
    guard let ekPtr, let ctOut, let ssOut,
          ekLen == mlKem768EkBytes,
          ctLen == mlKem768CtBytes,
          ssLen == mlKem768SsBytes else {
        return -2
    }
    guard isValidMlKem768EkModulus(ekPtr) else { return -3 }

    let ekData = Data(bytes: ekPtr, count: Int(ekLen))
    do {
        let publicKey = try MLKEM768.PublicKey(rawRepresentation: ekData)
        let result = try publicKey.encapsulate()
        let ct = result.encapsulated
        guard ct.count == Int(mlKem768CtBytes) else { return -4 }
        ct.copyBytes(to: ctOut, count: Int(mlKem768CtBytes))
        let copiedSs = result.sharedSecret.withUnsafeBytes { rawBuf -> Bool in
            guard rawBuf.count == Int(mlKem768SsBytes), let base = rawBuf.baseAddress else { return false }
            memcpy(ssOut, base, Int(mlKem768SsBytes))
            return true
        }
        return copiedSs ? 0 : -4
    } catch {
        return -3
    }
}

@_cdecl("minnex_apple_mlkem768_decaps")
public func minnex_apple_mlkem768_decaps(
    _ keyPtr: UnsafePointer<UInt8>?,
    _ inputLen: Int32,
    _ ctPtr: UnsafePointer<UInt8>?,
    _ ctLen: Int32,
    _ ssOut: UnsafeMutablePointer<UInt8>?,
    _ ssLen: Int32
) -> Int32 {
    guard #available(macOS 26.0, *) else { return -1 }
    guard let keyPtr, let ctPtr, let ssOut,
          ctLen == mlKem768CtBytes,
          ssLen == mlKem768SsBytes else {
        return -2
    }
    guard inputLen == mlKem768SeedBytes || inputLen == mlKem768IcrBytes else {
        return -5
    }

    var rawMaterial = Data(bytes: keyPtr, count: Int(inputLen))
    defer { rawMaterial.resetBytes(in: 0..<rawMaterial.count) }
    let ctData = Data(bytes: ctPtr, count: Int(ctLen))
    do {
        let kem: MLKEM768.PrivateKey
        if inputLen == mlKem768SeedBytes {
            kem = try MLKEM768.PrivateKey(seedRepresentation: rawMaterial, publicKey: nil)
        } else {
            kem = try MLKEM768.PrivateKey(integrityCheckedRepresentation: rawMaterial)
        }
        let shared = try kem.decapsulate(ctData)
        let copied = shared.withUnsafeBytes { rawBuf -> Bool in
            guard rawBuf.count == Int(mlKem768SsBytes), let base = rawBuf.baseAddress else { return false }
            memcpy(ssOut, base, Int(mlKem768SsBytes))
            return true
        }
        return copied ? 0 : -4
    } catch {
        return -3
    }
}

@_cdecl("minnex_apple_mldsa65_verify")
public func minnex_apple_mldsa65_verify(
    _ pkPtr: UnsafePointer<UInt8>?,
    _ pkLen: Int32,
    _ msgPtr: UnsafePointer<UInt8>?,
    _ msgLen: Int32,
    _ sigPtr: UnsafePointer<UInt8>?,
    _ sigLen: Int32
) -> Int32 {
    guard #available(macOS 26.0, *) else { return -1 }
    guard let pkPtr, let sigPtr,
          pkLen == mlDsa65PkBytes,
          sigLen == mlDsa65SigBytes,
          msgLen >= 0 else {
        return -2
    }
    if msgLen > 0 && msgPtr == nil { return -2 }

    let pkData = Data(bytes: pkPtr, count: Int(pkLen))
    let msgData = msgLen == 0 ? Data() : Data(bytes: msgPtr!, count: Int(msgLen))
    let sigData = Data(bytes: sigPtr, count: Int(sigLen))
    do {
        let publicKey = try MLDSA65.PublicKey(rawRepresentation: pkData)
        return publicKey.isValidSignature(sigData, for: msgData) ? 1 : 0
    } catch {
        return -3
    }
}
