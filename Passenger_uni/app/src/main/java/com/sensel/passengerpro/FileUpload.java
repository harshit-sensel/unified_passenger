package com.sensel.passengerpro;

import android.annotation.TargetApi;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Matrix;
import android.media.ExifInterface;
import android.os.Build;
import android.os.Environment;
import android.util.Log;


import com.sensel.passengerpro.Config;

import java.io.DataOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileNotFoundException;
import java.io.FileOutputStream;
import java.io.IOException;
import java.net.HttpURLConnection;
import java.net.MalformedURLException;
import java.net.ProtocolException;
import java.net.URL;

/**
 * Created by User on 23-02-2017.
 */

public class FileUpload {


    public String compressImage(String imageUri) {
        String filePath = imageUri;
        Bitmap bmp = null;
        Bitmap scaledBitmap = null;

        BitmapFactory.Options options = new BitmapFactory.Options();
        options.inJustDecodeBounds = true;
        BitmapFactory.decodeFile(filePath, options);

        int actualHeight = options.outHeight;
        int actualWidth = options.outWidth;
        if (actualHeight <= 0 || actualWidth <= 0) {
            return filePath;
        }
        Log.d("ImageSize:", "original " + actualWidth + "x" + actualHeight);

        // Preserve full frame & aspect ratio up to 1600px on the longest side for crisp, readable photos
        float maxDimension = 1600.0f;
        float longestSide = Math.max(actualWidth, actualHeight);
        if (longestSide > maxDimension) {
            float scale = maxDimension / longestSide;
            actualWidth = Math.max(1, Math.round(actualWidth * scale));
            actualHeight = Math.max(1, Math.round(actualHeight * scale));
        }

        options.inSampleSize = calculateInSampleSize(options, actualWidth, actualHeight);
        options.inJustDecodeBounds = false;
        options.inTempStorage = new byte[16 * 1024];

        try {
            bmp = BitmapFactory.decodeFile(filePath, options);
            if (bmp == null) {
                return filePath;
            }

            if (bmp.getWidth() != actualWidth || bmp.getHeight() != actualHeight) {
                scaledBitmap = Bitmap.createScaledBitmap(bmp, actualWidth, actualHeight, true);
                if (scaledBitmap != bmp) {
                    bmp.recycle();
                }
                bmp = null;
            } else {
                scaledBitmap = bmp;
                bmp = null;
            }

            // Apply EXIF rotation only when needed so photos appear upright without cropping
            try {
                ExifInterface exif = new ExifInterface(filePath);
                int orientation = exif.getAttributeInt(ExifInterface.TAG_ORIENTATION, ExifInterface.ORIENTATION_NORMAL);
                int degrees = 0;
                if (orientation == ExifInterface.ORIENTATION_ROTATE_90) {
                    degrees = 90;
                } else if (orientation == ExifInterface.ORIENTATION_ROTATE_180) {
                    degrees = 180;
                } else if (orientation == ExifInterface.ORIENTATION_ROTATE_270) {
                    degrees = 270;
                }
                if (degrees != 0) {
                    Matrix matrix = new Matrix();
                    matrix.postRotate(degrees);
                    Bitmap rotated = Bitmap.createBitmap(
                            scaledBitmap, 0, 0, scaledBitmap.getWidth(), scaledBitmap.getHeight(), matrix, true);
                    if (rotated != scaledBitmap) {
                        scaledBitmap.recycle();
                    }
                    scaledBitmap = rotated;
                }
            } catch (IOException e) {
                e.printStackTrace();
            }

            String filename = getFilename(filePath);
            try (FileOutputStream out = new FileOutputStream(filename)) {
                scaledBitmap.compress(Bitmap.CompressFormat.JPEG, 90, out);
            } catch (IOException e) {
                e.printStackTrace();
                return filePath;
            }

            return filename;
        } catch (OutOfMemoryError exception) {
            exception.printStackTrace();
            return filePath;
        } finally {
            if (bmp != null && !bmp.isRecycled()) {
                bmp.recycle();
            }
            if (scaledBitmap != null && !scaledBitmap.isRecycled()) {
                scaledBitmap.recycle();
            }
        }
    }

    public String getFilename() {
        return getFilename(null);
    }

    private String getFilename(String sourceImagePath) {
        File dir = null;
        if (sourceImagePath != null && !sourceImagePath.isEmpty()) {
            File parent = new File(sourceImagePath).getParentFile();
            if (parent != null && (parent.exists() || parent.mkdirs())) {
                dir = parent;
            }
        }
        if (dir == null && MainActivity.context != null) {
            dir = MainActivity.context.getExternalFilesDir(Environment.DIRECTORY_PICTURES);
        }
        if (dir == null) {
            dir = new File(
                    Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES),
                    Config.IMAGE_DIRECTORY_NAME);
        }
        if (!dir.exists()) {
            dir.mkdirs();
        }
        return dir.getAbsolutePath() + "/Checklist_" + System.currentTimeMillis() + ".jpg";
    }

    public int calculateInSampleSize(BitmapFactory.Options options, int reqWidth, int reqHeight) {
        final int height = options.outHeight;
        final int width = options.outWidth;
        int inSampleSize = 1;

        if (height > reqHeight || width > reqWidth) {
            final int heightRatio = Math.round((float) height / (float) reqHeight);
            final int widthRatio = Math.round((float) width / (float) reqWidth);
            inSampleSize = heightRatio < widthRatio ? heightRatio : widthRatio;
        }
        final float totalPixels = width * height;
        final float totalReqPixelsCap = reqWidth * reqHeight * 2;
        while (totalPixels / (inSampleSize * inSampleSize) > totalReqPixelsCap) {
            inSampleSize++;
        }

        return inSampleSize;

    }

    //Upload file
    public String uploadFile(String filePath) {
        return sendFile(filePath);
    }

    public String uploadFileWithName(String filePath, String customFileName) {
        return sendFileWithName(filePath, customFileName);
    }

    @TargetApi(Build.VERSION_CODES.FROYO)
    public static String sendFile(String filePath) {
        return sendFileWithName(filePath, null);
    }

    @TargetApi(Build.VERSION_CODES.FROYO)
    public static String sendFileWithName(String filePath, String customFileName) {       // send large file in multiparts
        String response = "";

        HttpURLConnection connection = null;
        DataOutputStream outputStream = null;

        String fileName = "img1.jpg"; //any file which is available on device
        String pathToOurFile = filePath;
        String urlServer = Config.FILE_UPLOAD_URL;// Your server URL (ashx http handler)
        //if(CheckList.checkList_flag)
            urlServer = Config.FILE_UPLOAD_URL_UP;

        String lineEnd = "\r\n";
        String twoHyphens = "--";
        String boundary = "*****";

        int bytesRead, bytesAvailable, bufferSize;
        byte[] buffer;
        int maxBufferSize = 1 * 1024 * 1024;

        try {
            File sourceFile = new File(filePath);
            fileName = (customFileName != null && !customFileName.isEmpty()) ? customFileName : sourceFile.getName();
            FileInputStream fileInputStream = new FileInputStream(sourceFile);

            if (!urlServer.contains("fileName=")) {
                urlServer = urlServer + (urlServer.contains("?") ? "&" : "?") + "fileName=" + fileName;
            }

            URL url = new URL(urlServer);

            connection = (HttpURLConnection) url.openConnection();

            // Allow Inputs & Outputs
            connection.setDoInput(true);
            connection.setDoOutput(true);
            connection.setUseCaches(false);

            // Enable POST method
            connection.setRequestMethod("POST");

            connection.setRequestProperty("Connection", "Keep-Alive");
            connection.setRequestProperty("X-App-Key", UrlConfig.API_SECURITY_KEY);
            connection.setRequestProperty("Content-Type", "multipart/form-data;boundary=" + boundary);

            outputStream = new DataOutputStream(connection.getOutputStream());
            outputStream.writeBytes(twoHyphens + boundary + lineEnd);
            outputStream.writeBytes("Content-Disposition: form-data; name=\"Filedata\";filename=\"" + fileName + "\"" + lineEnd);
            //outputStream.writeBytes("Content-Disposition: form-data; FilePath=\"~/Uploads/test\""+ lineEnd); // form parameters :
            outputStream.writeBytes(lineEnd);

            bytesAvailable = fileInputStream.available();
            bufferSize = Math.min(bytesAvailable, maxBufferSize);
            buffer = new byte[bufferSize];

            // Read file
            bytesRead = fileInputStream.read(buffer, 0, bufferSize);

            while (bytesRead > 0) {
                outputStream.write(buffer, 0, bufferSize);
                bytesAvailable = fileInputStream.available();
                bufferSize = Math.min(bytesAvailable, maxBufferSize);
                bytesRead = fileInputStream.read(buffer, 0, bufferSize);
            }

            outputStream.writeBytes(lineEnd);
            outputStream.writeBytes(twoHyphens + boundary + twoHyphens + lineEnd);

            // Responses from the server (code and message)
            // do not delete/comment the following two lines.
            int serverResponseCode = connection.getResponseCode();
            String serverResponseMessage = connection.getResponseMessage();

            Log.d("Response Code", "" + serverResponseCode);
            Log.d("Response Message", serverResponseMessage);


            fileInputStream.close();
            outputStream.flush();
            outputStream.close();
            if(serverResponseCode!=200)
            {

            }

            response = serverResponseCode+"";

        } catch (FileNotFoundException e) {
            e.printStackTrace();
        } catch (MalformedURLException e) {
            e.printStackTrace();
        } catch (ProtocolException e) {
            e.printStackTrace();
        } catch (IOException e) {
            e.printStackTrace();
        }

        return response;
    }
}
