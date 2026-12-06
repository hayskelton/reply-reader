import AVFoundation
import Foundation

@main
enum SmokeSpeech {
    static func main() async throws {
        let settings = try SpeechSettings(String(contentsOfFile: CommandLine.arguments[1], encoding: .utf8))
        let mode = CommandLine.arguments[2]
        do {
            let pcm = try await SpeechClient.audio(for: "A synthetic reply for the Mac test.", settings: settings)
            guard mode == "audio", pcm.count == 4800 else {
                throw NSError(domain: "Unexpected PCM response", code: 1)
            }
            let audio = try AVAudioPlayer(data: SpeechClient.wave(pcm))
            guard audio.numberOfChannels == 1, abs(audio.duration - 0.1) < 0.001 else {
                throw NSError(domain: "Unexpected duration or channel count", code: 1)
            }
        } catch SpeechFailure.declined where mode == "redirect" { return }
          catch SpeechFailure.invalidAudio where mode == "json" || mode == "partial" { return }
        if mode != "audio" { throw NSError(domain: "Expected this response to be rejected", code: 1) }
    }
}
