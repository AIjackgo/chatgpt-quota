import SwiftUI
import AppKit

extension Color {
    init(hex: Int) {
        self.init(.sRGB,
                  red: Double((hex >> 16) & 0xff) / 255.0,
                  green: Double((hex >> 8) & 0xff) / 255.0,
                  blue: Double(hex & 0xff) / 255.0,
                  opacity: 1.0)
    }
}

struct Theme {
    let dark: Bool
    let contrast: Bool

    init(dark: Bool) {
        self.dark = dark
        self.contrast = NSWorkspace.shared.accessibilityDisplayShouldIncreaseContrast
    }

    var surface: Color {
        contrast ? Color(nsColor: .windowBackgroundColor) : Color(hex: dark ? 0x122033 : 0xF9FBFE)
    }
    var foreground: Color {
        contrast ? Color(nsColor: .labelColor) : Color(hex: dark ? 0xF4F8FD : 0x17283B)
    }
    var subtle: Color {
        contrast ? Color(nsColor: .labelColor) : Color(hex: dark ? 0xB4C4D4 : 0x4E6279)
    }
    var line: Color {
        contrast ? Color(nsColor: .separatorColor) : Color(hex: dark ? 0x34465B : 0xD6E1EA)
    }
    var green: Color {
        contrast ? Color(nsColor: .controlAccentColor) : Color(hex: dark ? 0x59E1BA : 0x006D59)
    }
    var amber: Color {
        contrast ? Color(nsColor: .labelColor) : Color(hex: dark ? 0xFFCA75 : 0x955100)
    }
    var red: Color {
        contrast ? Color(nsColor: .labelColor) : Color(hex: dark ? 0xFF9999 : 0xB22536)
    }
    var hover: Color {
        contrast ? Color(nsColor: .controlBackgroundColor) : Color(hex: dark ? 0x24374D : 0xE5EDF5)
    }
}
