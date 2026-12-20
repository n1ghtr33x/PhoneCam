import AVFoundation
import SwiftUI
import UIKit

/// Превью камеры: тап — фокус, щипок — зум.
struct PreviewView: UIViewRepresentable {
    let session: AVCaptureSession
    var zoom: Double
    var maxZoom: Double
    var onFocus: (CGPoint) -> Void
    var onZoom: (Double) -> Void

    func makeUIView(context: Context) -> PreviewUIView {
        let view = PreviewUIView()
        view.previewLayer.session = session
        view.previewLayer.videoGravity = .resizeAspect
        return view
    }

    func updateUIView(_ view: PreviewUIView, context: Context) {
        view.zoom = zoom
        view.maxZoom = maxZoom
        view.onFocus = onFocus
        view.onZoom = onZoom
        // Соединение слоя появляется только после запуска камеры: тогда и задаётся ориентация.
        view.setNeedsLayout()
    }
}

final class PreviewUIView: UIView {
    var zoom = 1.0
    var maxZoom = 1.0
    var onFocus: ((CGPoint) -> Void)?
    var onZoom: ((Double) -> Void)?

    private var pinchStart = 1.0
    private let marker = UIView(frame: CGRect(x: 0, y: 0, width: 72, height: 72))

    override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }

    var previewLayer: AVCaptureVideoPreviewLayer {
        guard let layer = layer as? AVCaptureVideoPreviewLayer else {
            preconditionFailure("layerClass задан выше")
        }
        return layer
    }

    override init(frame: CGRect) {
        super.init(frame: frame)
        backgroundColor = .black
        marker.layer.borderColor = UIColor.systemYellow.cgColor
        marker.layer.borderWidth = 1.5
        marker.layer.cornerRadius = 6
        marker.alpha = 0
        marker.isUserInteractionEnabled = false
        addSubview(marker)
        addGestureRecognizer(UITapGestureRecognizer(target: self, action: #selector(tapped)))
        addGestureRecognizer(UIPinchGestureRecognizer(target: self, action: #selector(pinched)))
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) не используется") }

    override func layoutSubviews() {
        super.layoutSubviews()
        guard let connection = previewLayer.connection, connection.isVideoOrientationSupported else { return }
        switch window?.windowScene?.interfaceOrientation {
        case .landscapeLeft: connection.videoOrientation = .landscapeLeft
        case .landscapeRight: connection.videoOrientation = .landscapeRight
        case .portraitUpsideDown: connection.videoOrientation = .portraitUpsideDown
        default: connection.videoOrientation = .portrait
        }
    }

    @objc private func tapped(_ gesture: UITapGestureRecognizer) {
        let point = gesture.location(in: self)
        onFocus?(previewLayer.captureDevicePointConverted(fromLayerPoint: point))
        marker.center = point
        marker.alpha = 1
        marker.transform = CGAffineTransform(scaleX: 1.3, y: 1.3)
        UIView.animate(withDuration: 0.2) { self.marker.transform = .identity }
        UIView.animate(withDuration: 0.3, delay: 0.8) { self.marker.alpha = 0 }
    }

    @objc private func pinched(_ gesture: UIPinchGestureRecognizer) {
        if gesture.state == .began { pinchStart = zoom }
        onZoom?(min(max(pinchStart * Double(gesture.scale), 1), maxZoom))
    }
}
