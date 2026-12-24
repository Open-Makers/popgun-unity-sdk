cask "popgun-arena-unity" do
  version "0.21.0"
  sha256 "e118337dc4bbbb1bf8b6163d2963cfcc0c9ec09892fd861053d47f21e6a3977b"

  url "https://github.com/Open-Makers/popgun-unity-sdk/releases/download/v#{version}/popgun-arena-unity-v#{version}-macos.zip"
  name "PopGun Arena Unity"
  desc "Standalone Unity 6 Space Arena multiplayer game powered by PopGun"
  homepage "https://github.com/Open-Makers/popgun-unity-sdk"

  depends_on :macos

  app "PopGun Arena Unity.app"

  postflight_steps do
    run "/usr/bin/xattr",
        args:         ["-dr", "com.apple.quarantine", "{{appdir}}/PopGun Arena Unity.app"],
        must_succeed: false
  end

  zap trash: [
    "~/Library/Application Support/Open-Makers/PopGun Arena Unity",
    "~/Library/Logs/Open-Makers/PopGun Arena Unity",
    "~/Library/Preferences/gg.maxc.popgun.arena.unity.plist",
    "~/Library/Saved Application State/gg.maxc.popgun.arena.unity.savedState",
  ]

  caveats <<~EOS
    PopGun Arena Unity is currently ad-hoc signed. If macOS Gatekeeper blocks launch:
      xattr -cr "#{appdir}/PopGun Arena Unity.app"
    or open System Settings -> Privacy & Security -> Open Anyway.
  EOS
end
