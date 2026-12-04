//
//  IsJITEnabled.swift
//  MeloNX
//
//  Created by Stossy11 on 10/02/2025.
//

import Foundation
import Darwin
import MachO
import Metal

let CS_DEBUGGED = 0x10000000

@_silgen_name("csops")
func csops(pid: Int32, ops: Int32, useraddr: UnsafeMutableRawPointer?, usersize: Int32) -> Int32

func jitEnabled() -> Bool {
    // The integrated allocator follows Husk's pre-TXM path used on A13/iOS 17:
    // the JIT provider marks the process debugged, then Ryujinx creates and
    // verifies its own RW/RX cache. TXM needs a separate debugger-serviced path.
    if #available(iOS 19.0, *), ProcessInfo.processInfo.hasTXM {
        return false
    }

    guard checkDebugged() else {
        return false
    }

    // This initializes the exact cache used by Ryujinx, and the allocator runs
    // an ARM64 write/read/execute self-test before reporting success.
    return RyujinxController.attemptToMapDualMapping()
}

func checkDebugged() -> Bool {
    var flags: Int = 0
    if checkAppEntitlement("dynamic-codesigning") {
        return true
    }
    return csops(pid: getpid(), ops: 0, useraddr: &flags, usersize: Int32(MemoryLayout.size(ofValue: flags))) == 0 && (flags & Int(CS_DEBUGGED)) != 0
}

// thank you nikki (nythepegasus)
extension FileManager {
    func filePath(atPath path: String, withLength length: Int) -> String? {
        guard let file = try? contentsOfDirectory(atPath: path).filter({ $0.count == length }).first else { return nil }
        return "\(path)/\(file)"
    }
}

enum DeviceCpu {
    case mseries
    case aseries
}

struct ChipInfo {
    let series: DeviceCpu
    let number: Int
}



public extension ProcessInfo {
    var hasTXMClassic: Bool {
        ProcessInfo.processInfo.isiOSAppOnMac ? false :
        { if let boot = FileManager.default.filePath(atPath: "/System/Volumes/Preboot", withLength: 36), let file = FileManager.default.filePath(atPath: "\(boot)/boot", withLength: 96) { return access("\(file)/usr/standalone/firmware/FUD/Ap,TrustedExecutionMonitor.img4", F_OK) == 0 } else { return (FileManager.default.filePath(atPath: "/private/preboot", withLength: 96).map { access("\($0)/usr/standalone/firmware/FUD/Ap,TrustedExecutionMonitor.img4", F_OK) == 0 }) ?? false } }()
    }
    
    var hasTXM: Bool {
        guard !isTXMIOKit() else { return true }
        
        if #available(iOS 27, *) {
            let lastNonTXM = 12 // A12
            let chipInfo = parseChipInfo()
            
            if let info = chipInfo, info.series == .aseries {
                return info.number > lastNonTXM
            }
            
            return true
        }
        
        if #available(iOS 26.6, *), !hasTXMClassic {
            let firstTXM = 15 // A15
            let iPadTXM = 2 // M2
            let chipInfo = parseChipInfo()
            
            if let info = chipInfo {
                if info.series == .mseries {
                    return info.number >= iPadTXM
                } else {
                    return info.number >= firstTXM
                }
            }
            
            return false
        }
        
        return hasTXMClassic
    }
    
    func isTXMIOKit() -> Bool {
        // https://github.com/opa334/Dopamine/commit/e8438b4a64ead3997d2c70a575431cb1b4070fb9give
        let memory_map: io_registry_entry_t = IORegistryEntryFromPath(kIOMainPortDefault, "IODeviceTree:/chosen/memory-map")
        guard memory_map != 0 else { return false }
        
        let keysCF = IORegistryEntryCreateCFProperty(memory_map, kIORegistryEntryPropertyKeysKey as CFString, kCFAllocatorDefault, 0)?.takeUnretainedValue()
        IOObjectRelease(memory_map)
        guard let keys = keysCF as? [String] else { return false }
        CFRelease(keysCF)
        
        return keys.contains("TXM")
    }
    
    private func parseChipInfo() -> ChipInfo? {
        guard let device = MTLCreateSystemDefaultDevice() else { return nil }
        
        let name = device.name.uppercased()
        
        let pattern = "APPLE\\s+([MA])(\\d+)"
        guard let regex = try? NSRegularExpression(pattern: pattern),
            let match = regex.firstMatch(in: name, range: NSRange(name.startIndex..., in: name)),
            let letterRange = Range(match.range(at: 1), in: name),
            let numberRange = Range(match.range(at: 2), in: name),
            let number = Int(name[numberRange])
        else { return nil }
        
        switch name[letterRange] {
        case "M":
            return ChipInfo(series: .mseries, number: number)
        case "A":
            return ChipInfo(series: .aseries, number: number)
        default:
            return nil
        }
    }
}

