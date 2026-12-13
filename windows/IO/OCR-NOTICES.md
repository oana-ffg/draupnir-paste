# Local OCR components

- [TesseractOCR 5.5.8](https://www.nuget.org/packages/TesseractOCR/5.5.8) by Kees van Spelde, Apache License 2.0.
- [Tesseract](https://github.com/tesseract-ocr/tesseract), Apache License 2.0. The bundled English and Danish LSTM models match [tessdata_fast](https://github.com/tesseract-ocr/tessdata_fast/tree/87416418657359cb625c412a48b6e1d6d41c29bd) byte for byte and use the same license. See [tesseract.txt](tesseract.txt).
- [Leptonica](https://github.com/DanBloomberg/leptonica). See [leptonica.txt](leptonica.txt) for copyright and license.

The build verifies checksums of the OCR package and both models. OCR runs locally in a separate process. No language models are downloaded at runtime.
