#import <Foundation/Foundation.h>
#import <Vision/Vision.h>
#import <ImageIO/ImageIO.h>
#import <CoreGraphics/CoreGraphics.h>

static NSData * _Nullable readInputData(int argc, const char * _Nonnull argv[], NSString * _Nullable * _Nonnull errorOut) {
    for (int i = 1; i < argc; i++) {
        NSString *arg = [NSString stringWithUTF8String:argv[i]];
        if ([arg isEqualToString:@"--file"]) {
            if (i + 1 >= argc) {
                *errorOut = @"Missing file path after --file";
                return nil;
            }
            NSString *path = [NSString stringWithUTF8String:argv[i + 1]];
            NSError *readErr = nil;
            NSData *fileData = [NSData dataWithContentsOfFile:path options:0 error:&readErr];
            if (!fileData) {
                *errorOut = [NSString stringWithFormat:@"Failed to read file: %@", readErr.localizedDescription];
                return nil;
            }
            return fileData;
        }
    }

    NSFileHandle *stdinHandle = [NSFileHandle fileHandleWithStandardInput];
    NSError *err = nil;
    NSData *data = [stdinHandle readDataToEndOfFileAndReturnError:&err];
    if (!data) {
        *errorOut = [NSString stringWithFormat:@"Failed to read stdin: %@", err.localizedDescription];
        return nil;
    }
    return data;
}

int main(int argc, const char * argv[]) {
    @autoreleasepool {
        NSString *inputError = nil;
        NSData *imageData = readInputData(argc, argv, &inputError);
        if (!imageData || imageData.length == 0) {
            NSString *msg = inputError ?: @"No image bytes provided on stdin";
            fprintf(stderr, "%s\n", msg.UTF8String);
            return 2;
        }

        CGImageSourceRef source = CGImageSourceCreateWithData((__bridge CFDataRef)imageData, NULL);
        if (!source) {
            fprintf(stderr, "Failed to decode image source from input bytes\n");
            return 3;
        }

        CGImageRef cgImage = CGImageSourceCreateImageAtIndex(source, 0, NULL);
        CFRelease(source);
        if (!cgImage) {
            fprintf(stderr, "Failed to extract CGImage from input bytes\n");
            return 4;
        }

        const size_t imgWidth = CGImageGetWidth(cgImage);
        const size_t imgHeight = CGImageGetHeight(cgImage);

        VNRecognizeTextRequest *request = [[VNRecognizeTextRequest alloc] init];
        request.recognitionLevel = VNRequestTextRecognitionLevelAccurate;
        request.usesLanguageCorrection = NO;

        VNImageRequestHandler *handler = [[VNImageRequestHandler alloc] initWithCGImage:cgImage options:@{}];
        NSError *visionError = nil;
        BOOL ok = [handler performRequests:@[request] error:&visionError];
        CGImageRelease(cgImage);

        if (!ok) {
            fprintf(stderr, "Apple Vision OCR failed: %s\n", visionError.localizedDescription.UTF8String);
            return 5;
        }

        NSMutableArray<NSDictionary *> *results = [NSMutableArray array];
        for (VNRecognizedTextObservation *obs in request.results) {
            NSArray<VNRecognizedText *> *candidates = [obs topCandidates:1];
            if (candidates.count == 0) {
                continue;
            }
            VNRecognizedText *top = candidates[0];
            NSString *text = top.string;
            if (text.length == 0) {
                continue;
            }

            CGRect box = obs.boundingBox;
            double rawX = round(box.origin.x * (double)imgWidth);
            double rawY = round((1.0 - box.origin.y - box.size.height) * (double)imgHeight);
            double rawW = round(box.size.width * (double)imgWidth);
            double rawH = round(box.size.height * (double)imgHeight);

            NSInteger x = MAX(0, MIN((NSInteger)imgWidth, (NSInteger)rawX));
            NSInteger y = MAX(0, MIN((NSInteger)imgHeight, (NSInteger)rawY));
            NSInteger w = MAX(0, MIN((NSInteger)imgWidth - x, (NSInteger)rawW));
            NSInteger h = MAX(0, MIN((NSInteger)imgHeight - y, (NSInteger)rawH));

            if (w <= 0 || h <= 0) {
                continue;
            }

            [results addObject:@{
                @"text": text,
                @"x": @(x),
                @"y": @(y),
                @"width": @(w),
                @"height": @(h),
                @"confidence": @((double)top.confidence)
            }];
        }

        NSError *jsonError = nil;
        NSData *jsonData = [NSJSONSerialization dataWithJSONObject:results options:0 error:&jsonError];
        if (!jsonData) {
            fprintf(stderr, "Failed to serialize OCR JSON: %s\n", jsonError.localizedDescription.UTF8String);
            return 6;
        }

        fwrite(jsonData.bytes, 1, jsonData.length, stdout);
        fputc('\n', stdout);
        fflush(stdout);
        return 0;
    }
}
