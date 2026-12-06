"""
Train (fine-tune) a YOLO pothole detector and export it for the edge device.

1. Get a labelled pothole dataset in YOLO format (images/ + labels/, class 0 = pothole).
   Public options: Roboflow Universe "pothole" datasets, or RDD2022 (road damage; map class
   D40 = pothole). Add footage from YOUR cameras/roads — that matters more than anything else.
2. Edit data.yaml to point at it.
3. python training/train.py --data training/data.yaml --epochs 100
4. Copy the exported model to the device; on Jetson re-export to TensorRT *on the device*:
   yolo export model=pothole.pt format=engine half=True imgsz=640

Requires: pip install ultralytics  (a CUDA GPU is strongly recommended for training)
"""
from __future__ import annotations

import argparse


def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--data", default="training/data.yaml")
    p.add_argument("--base", default="yolo11n.pt", help="n/s for Jetson Orin Nano / Pi; m for AGX Orin")
    p.add_argument("--epochs", type=int, default=100)
    p.add_argument("--imgsz", type=int, default=640)
    p.add_argument("--batch", type=int, default=16)
    p.add_argument("--name", default="pothole")
    p.add_argument("--export", default="onnx", help="onnx (portable) or engine (TensorRT, on target GPU)")
    args = p.parse_args()

    from ultralytics import YOLO

    model = YOLO(args.base)
    model.train(
        data=args.data, epochs=args.epochs, imgsz=args.imgsz, batch=args.batch, name=args.name,
        patience=20,
        # Road footage augmentations: lighting changes, motion, no vertical flips (sky is up).
        hsv_v=0.5, degrees=2.0, fliplr=0.5, flipud=0.0, mosaic=1.0,
    )
    metrics = model.val()
    print(f"mAP50={metrics.box.map50:.3f}  mAP50-95={metrics.box.map:.3f}")
    path = model.export(format=args.export, imgsz=args.imgsz, half=args.export == "engine")
    print(f"Exported: {path}")


if __name__ == "__main__":
    main()
