import PhotosUI
import SwiftUI
import UniformTypeIdentifiers

// Choosing a picture: from Photos on an iPhone or iPad, where pictures live, and from the
// Finder's open panel on a Mac, where they are files — anywhere on the disk, the Photos
// library included in the panel's sidebar. PhotosPicker on a Mac offers the library alone.
// Either way what comes back is the picture's bytes, for each place to scale and send as
// it always has.

/// What the chosen picture's bytes are handed to. Nothing is called if none was chosen.
typealias PictureChosen = @MainActor (Data) async -> Void

/// A button that chooses a picture.
struct PicturePickerButton<Label: View>: View {
    var onPick: PictureChosen
    @ViewBuilder var label: () -> Label
    @State private var choosing = false

    var body: some View {
        #if os(macOS)
        Button { choosing = true } label: { label() }
            .picturePicker(isPresented: $choosing, onPick: onPick)
        #else
        PhotosItemButton(onPick: onPick, label: label)
        #endif
    }
}

extension View {
    /// Chooses a picture while `isPresented` is true: the open panel on a Mac, Photos elsewhere.
    func picturePicker(isPresented: Binding<Bool>, onPick: @escaping PictureChosen) -> some View {
        modifier(PicturePicking(isPresented: isPresented, onPick: onPick))
    }
}

private struct PicturePicking: ViewModifier {
    @Binding var isPresented: Bool
    var onPick: PictureChosen
    @Environment(Session.self) private var session
    #if !os(macOS)
    @State private var item: PhotosPickerItem?
    #endif

    func body(content: Content) -> some View {
        #if os(macOS)
        content.fileImporter(isPresented: $isPresented, allowedContentTypes: [.image]) { result in
            guard case .success(let url) = result else { return }
            // Outside the sandbox: the panel hands over the right to read this one file.
            let granted = url.startAccessingSecurityScopedResource()
            let data = try? Data(contentsOf: url)
            if granted { url.stopAccessingSecurityScopedResource() }
            guard let data else {
                session.toasts.show("That picture couldn't be read.", .error)
                return
            }
            Task { await onPick(data) }
        }
        #else
        content
            .photosPicker(isPresented: $isPresented, selection: $item, matching: .images)
            .onChange(of: item) { _, chosen in
                guard let chosen else { return }
                item = nil
                Task {
                    guard let data = try? await chosen.loadTransferable(type: Data.self) else {
                        session.toasts.show("That picture couldn't be read.", .error)
                        return
                    }
                    await onPick(data)
                }
            }
        #endif
    }
}

#if !os(macOS)
/// PhotosPicker as a button, which keeps the system's own presentation of it.
private struct PhotosItemButton<Label: View>: View {
    var onPick: PictureChosen
    @ViewBuilder var label: () -> Label
    @Environment(Session.self) private var session
    @State private var item: PhotosPickerItem?

    var body: some View {
        PhotosPicker(selection: $item, matching: .images) { label() }
            .onChange(of: item) { _, chosen in
                guard let chosen else { return }
                item = nil
                Task {
                    guard let data = try? await chosen.loadTransferable(type: Data.self) else {
                        session.toasts.show("That picture couldn't be read.", .error)
                        return
                    }
                    await onPick(data)
                }
            }
    }
}
#endif
