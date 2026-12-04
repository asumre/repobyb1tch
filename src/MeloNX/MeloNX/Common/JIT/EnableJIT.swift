//
//  EnableJIT.swift
//  MeloNX
//
//  Created by Stossy11 on 3/5/2026.
//

import UIKit
import Darwin

enum JITProvider: String, Identifiable, CaseIterable {
    case disabled = "None"
    case stosdebug = "StosDebug"
    case stosdebugLC = "StosDebug (LC)"
    case stikdebug = "StikDebug"
    case stikdebugLC = "StikDebug (LC)"
    case trollstore = "TrollStore"
    
    var id: String { rawValue }
    
    var displayName: String {
        String(localized: String.LocalizationValue(rawValue))
    }
    
    var isLC: Bool {
        rawValue.hasSuffix("(LC)")
    }
}

class EnableJIT {
    private static var provider: JITProvider?
    private static let bundle = Bundle.main.hostBundleIdentifier!
    
    private static func openURL(_ url: URL) {
        defer { provider = nil }
        let uiApplication = UIApplication.shared
        
        if provider?.isLC == true, let base64 = url.absoluteString.toBase64URLSafe() {
            let liveContainer = URL(string: "livecontainer://open-web-page?url=\(base64)")!
            uiApplication.open(liveContainer, options: [:], completionHandler: nil)
            return
        }
        
        uiApplication.open(url, options: [:], completionHandler: nil)
    }
    
    static func enableJIT(_ prov: String) {
        enableJIT(JITProvider(rawValue: prov) ?? .disabled)
    }
    
    static func enableJIT(_ provider: JITProvider) {
        self.provider = nil
        guard !RyujinxController.shared.isJITEnabled, provider != .disabled else { return }
        self.provider = provider
        
        switch provider {
        case .stikdebug, .stikdebugLC: enableJITStik()
        case .stosdebug, .stosdebugLC: enableJITStos()
        case .trollstore: enableJITTrollStore()
        default: break
        }
    }
    
    private static func enableJITStos() {
        let urlScheme: String = "stosdebug://enableJIT?bundleId=\(bundle)&appName=MeloNX&pid=\(getpid())"
        guard let launchURL = URL(string: urlScheme) else { return }
        
        openURL(launchURL)
    }
    
    private static func enableJITTrollStore() {
        let urlScheme = "apple-magnifier://enable-jit?bundle-id=\(bundle)"
        guard let launchURL = URL(string: urlScheme), UIApplication.shared.canOpenURL(launchURL) else { return }
        
        openURL(launchURL)
    }
    
    private static func enableJITStik() {
        // Match Husk's external StikDebug hand-off: identify the already-running
        // process by PID and retain bundle-id as the normal-install fallback.
        // On the pre-TXM iOS 17 path the provider marks the running process
        // debugged; Ryujinx then creates its own RW/RX aliases locally. No BRK
        // trap script is sent because TrollStore's short attach does not service it.
        var components = URLComponents(string: "stikjit://enable-jit")!
        components.queryItems = [
            URLQueryItem(name: "bundle-id", value: bundle),
            URLQueryItem(name: "pid", value: String(getpid()))
        ]

        if let launchURL = components.url {
            openURL(launchURL)
        }
    }
}

extension String {
    func toBase64URLSafe() -> String? {
        guard let data = self.data(using: .utf8) else { return nil }
        let base64 = data.base64EncodedString()
        
        return base64
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .trimmingCharacters(in: CharacterSet(charactersIn: "="))
    }
}
