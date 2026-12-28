//! One worker request. Only re-encoded pixels or recognized text may leave
//! the decoder. Never forward the source container, metadata or extra frames.
use windows::{
    Foundation::{PropertyType, PropertyValue},
    Graphics::Imaging::*,
    Media::Ocr::OcrEngine,
    Storage::Streams::{Buffer, DataReader, DataWriter, InMemoryRandomAccessStream},
    core::{Error, HSTRING, Result},
};

// Mirrors ImageWorker.Request. All capacities are supplied by the shell,
// never by the sender of the image. No borrowed data survives the call.
#[repr(C)]
struct Request {
    mode: i32,
    kind: i32,
    identity: i32,
    input_pixels: u32,
    pixels: u32,
    blob: u32,
    thumb_side: u32,
    thumb_bytes: u32,
    text: u32,
}

// A callback consumes a borrowed slice synchronously. A nonzero return
// stops the job, and the managed caller reports the original exception.
type Emit = extern "C" fn(part: i32, data: *const u8, size: i32, width: i32, height: i32) -> i32;
const PART: i32 = 0;
const BGRA: i32 = 1;
const LOCAL_OCR: i32 = 2;

fn send(emit: Emit, part: i32, data: &[u8], w: i32, h: i32) -> Result<()> {
    if emit(part, data.as_ptr(), data.len().try_into()?, w, h) != 0 {
        return Err(Error::empty());
    }
    Ok(())
}

#[unsafe(no_mangle)]
unsafe extern "C" fn process_image(req: &Request, bytes: *const u8, len: i32, emit: Emit) -> i32 {
    super::invoke(|| {
        if len <= 0 || bytes.is_null() {
            return Ok(4);
        }
        // SAFETY: ImageWorker pins its array for this call and passes its actual length.
        let input = unsafe { std::slice::from_raw_parts(bytes, len as usize) };
        let stream = InMemoryRandomAccessStream::new()?;
        {
            let writer = DataWriter::CreateDataWriter(&stream.GetOutputStreamAt(0)?)?;
            // Bound the writer's staging buffer even for a 256 MiB DIB.
            for chunk in input.chunks(4 * 1024 * 1024) {
                writer.WriteBytes(chunk)?;
                if writer.StoreAsync()?.join()? != chunk.len() as u32 {
                    return Err(Error::empty());
                }
            }
            if !writer.FlushAsync()?.join()? {
                return Err(Error::empty());
            }
        }
        stream.Seek(0)?;
        let decoder = BitmapDecoder::CreateAsync(&stream)?.join()?;
        let (w, h) = (decoder.PixelWidth()?, decoder.PixelHeight()?);
        if w == 0 || h == 0 || u64::from(w) * u64::from(h) > u64::from(req.input_pixels) {
            return Ok(3);
        }
        // ImagePolicy.KindCode. The shell wraps a validated DIB as a BMP.
        let expected = match req.kind {
            1 => BitmapDecoder::BmpDecoderId()?,
            2 => BitmapDecoder::PngDecoderId()?,
            3 => BitmapDecoder::WebpDecoderId()?,
            4 => BitmapDecoder::JpegDecoderId()?,
            5 => BitmapDecoder::HeifDecoderId()?,
            6 => BitmapDecoder::TiffDecoderId()?,
            _ => return Ok(4),
        };
        if decoder.DecoderInformation()?.CodecId()? != expected {
            return Ok(4);
        }
        let write = |bytes: &[u8]| send(emit, PART, bytes, 0, 0);
        let decode = |side, alpha| {
            let (width, height) = size(w, h, req.pixels, side);
            let transform = BitmapTransform::new()?;
            transform.SetScaledWidth(width)?;
            transform.SetScaledHeight(height)?;
            transform.SetInterpolationMode(BitmapInterpolationMode::Fant)?;
            decoder
                .GetSoftwareBitmapTransformedAsync(
                    BitmapPixelFormat::Bgra8,
                    alpha,
                    &transform,
                    ExifOrientationMode::RespectExifOrientation,
                    ColorManagementMode::DoNotColorManage,
                )?
                .join()
        };
        match req.mode {
            1 => {
                let bitmap = decode(u32::MAX, BitmapAlphaMode::Straight)?;
                let (kind, bytes) = still(req.kind, |quality| encode(&bitmap, quality, req.blob))?;
                write(&[kind])?;
                write(&bytes)?;
            }
            2 => {
                let bitmap = decode(u32::MAX, BitmapAlphaMode::Straight)?;
                // A missing optional PNG still leaves a usable CF_DIBV5.
                write(&encode(&bitmap, 0., req.blob)?)?;
                let (width, height) = (bitmap.PixelWidth()?, bitmap.PixelHeight()?);
                let count = u32::try_from(i64::from(width) * i64::from(height) * 4)?;
                let buffer = Buffer::Create(count)?;
                bitmap.CopyToBuffer(&buffer)?;
                let mut pixels = vec![0; count as usize];
                DataReader::FromBuffer(&buffer)?.ReadBytes(&mut pixels)?;
                send(emit, BGRA, &pixels, width, height)?;
            }
            3 | 4 => {
                let thumb = decode(req.thumb_side, BitmapAlphaMode::Straight)?;
                let mut preview = Vec::new();
                for quality in [0., 0.8, 0.6] {
                    preview = encode(&thumb, quality, req.thumb_bytes)?;
                    if !preview.is_empty() {
                        break;
                    }
                }
                // Flush before OCR so the parent switches to its OCR deadline.
                write(&preview)?;
                if req.mode == 4 {
                    let engine = ocr_engine(req.identity != 0)?;
                    let cap = if engine.is_some() {
                        OcrEngine::MaxImageDimension()?.min(4096)
                    } else {
                        4096
                    };
                    let bitmap = decode(cap, BitmapAlphaMode::Ignore)?;
                    if let Some(engine) = engine {
                        let lines = engine.RecognizeAsync(&bitmap)?.join()?.Lines()?;
                        let mut text = String::new();
                        for i in 0..lines.Size()? {
                            if i != 0 {
                                text.push('\n');
                            }
                            text.push_str(&String::try_from(lines.GetAt(i)?.Text()?)?);
                            if text.len() > req.text as usize {
                                return Err(Error::empty());
                            }
                        }
                        write(text.as_bytes())?;
                    } else {
                        // Only the local engine receives this PNG, at most 4096² pixels.
                        let png = encode(&bitmap, 0., i32::MAX as u32)?;
                        send(emit, LOCAL_OCR, &png, 0, 0)?;
                    }
                }
            }
            _ => return Ok(5),
        }
        Ok(0)
    })
}

fn ocr_engine(identity: bool) -> Result<Option<OcrEngine>> {
    if !identity {
        return Ok(None);
    }
    match OcrEngine::TryCreateFromUserProfileLanguages() {
        Ok(engine) => Ok(Some(engine)),
        // No matching language returns a null interface. Real OCR errors
        // must fail inspection so the parent keeps the clip private.
        Err(e) if e.code() == Error::empty().code() => Ok(None),
        Err(e) => Err(e),
    }
}

// Floor both dimensions, including the extreme aspect ratio where a scaled
// side would be less than one pixel. Rounding can overshoot the pixel cap.
fn size(w: u32, h: u32, pixels: u32, side: u32) -> (u32, u32) {
    let scale = (pixels as f64 / (w as f64 * h as f64))
        .sqrt()
        .min(side as f64 / w.max(h) as f64)
        .min(1.);
    let scaled = |value: u32| ((value as f64 * scale) as u32).clamp(1, pixels);
    (scaled(w), scaled(h))
}

fn still(kind: i32, mut encode: impl FnMut(f32) -> Result<Vec<u8>>) -> Result<(u8, Vec<u8>)> {
    if !matches!(kind, 4 | 5) {
        let png = encode(0.)?;
        if !png.is_empty() {
            return Ok((2, png));
        }
    }
    let jpeg = encode(0.9)?;
    if jpeg.is_empty() {
        return Err(Error::empty());
    }
    Ok((4, jpeg))
}

// Zero quality selects lossless PNG. Empty means the encoded frame exceeded
// the caller's limit. Check before allocating a second copy of the output.
fn encode(bitmap: &SoftwareBitmap, quality: f32, limit: u32) -> Result<Vec<u8>> {
    let stream = InMemoryRandomAccessStream::new()?;
    let encoder = if quality > 0. {
        let options = BitmapPropertySet::new()?;
        let value =
            BitmapTypedValue::Create(&PropertyValue::CreateSingle(quality)?, PropertyType::Single)?;
        options.Insert(&HSTRING::from("ImageQuality"), &value)?;
        let encoder = BitmapEncoder::CreateWithEncodingOptionsAsync(
            BitmapEncoder::JpegEncoderId()?,
            &stream,
            &options,
        )?
        .join()?;
        encoder.SetSoftwareBitmap(&SoftwareBitmap::ConvertWithAlpha(
            bitmap,
            BitmapPixelFormat::Bgra8,
            BitmapAlphaMode::Ignore,
        )?)?;
        encoder
    } else {
        let encoder =
            BitmapEncoder::CreateAsync(BitmapEncoder::PngEncoderId()?, &stream)?.join()?;
        encoder.SetSoftwareBitmap(bitmap)?;
        encoder
    };
    encoder.FlushAsync()?.join()?;
    let size = stream.Size()?;
    if size > u64::from(limit) {
        return Ok(Vec::new());
    }
    let reader = DataReader::CreateDataReader(&stream.GetInputStreamAt(0)?)?;
    if size == 0 || reader.LoadAsync(size as u32)?.join()? != size as u32 {
        return Err(Error::empty());
    }
    let mut bytes = vec![0; size as usize];
    reader.ReadBytes(&mut bytes)?;
    Ok(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scaling_respects_both_limits() {
        assert_eq!(
            size(64 * 1024 * 1024, 1, 24_000_000, u32::MAX),
            (24_000_000, 1)
        );
        assert_eq!(size(800, 170, 24_000_000, 512), (512, 108));
        assert_eq!(size(16, 8, 24_000_000, 512), (16, 8));
    }

    #[test]
    fn primary_frame_and_oversize_fallback() {
        let encode = |q| Ok(vec![if q == 0. { 1 } else { 2 }]);
        for kind in [1, 2, 3, 6] {
            assert_eq!(still(kind, encode).unwrap(), (2, vec![1]));
        }
        for kind in [4, 5] {
            assert_eq!(still(kind, encode).unwrap(), (4, vec![2]));
        }
        assert_eq!(
            still(2, |q| Ok(if q == 0. { vec![] } else { vec![3] })).unwrap(),
            (4, vec![3])
        );
        assert!(still(4, |_| Ok(vec![])).is_err());
        assert!(still(2, |_| Err(Error::empty())).is_err());
    }
}
