plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.linksuite.app"
    compileSdk = 34

    defaultConfig {
        applicationId = "com.linksuite.app"
        minSdk = 26
        targetSdk = 34
        versionCode = 1
        versionName = "0.1.0"
    }

    // Without this, Gradle auto-generates a fresh debug.keystore per machine
    // (or per CI runner, since GitHub Actions runners are stateless VMs).
    // Every build then has a different signing key, and Android refuses to
    // install an APK over an existing install signed with a different key
    // ("App not installed"). Committing a fixed debug keystore makes every
    // build — local or CI — sign identically, so updates install cleanly.
    signingConfigs {
        getByName("debug") {
            storeFile = file("../keystore/debug.keystore")
            storePassword = "android"
            keyAlias = "androiddebugkey"
            keyPassword = "android"
        }
    }

    buildTypes {
        getByName("debug") {
            signingConfig = signingConfigs.getByName("debug")
        }
    }

    buildFeatures { compose = true }
    composeOptions { kotlinCompilerExtensionVersion = "1.5.8" }

    // Must match kotlinOptions.jvmTarget below, or compileDebugKotlin fails
    // with "Inconsistent JVM-target compatibility" (javac defaults to 1.8
    // otherwise, while compileDebugKotlin targets 17).
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
}

dependencies {
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.activity:activity-compose:1.9.0")
    implementation("androidx.compose.material3:material3:1.2.1")
    implementation("androidx.lifecycle:lifecycle-service:2.8.0")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.1")
    implementation("com.journeyapps:zxing-android-embedded:4.3.0") // QR pairing scanner UI
    implementation("com.squareup.okhttp3:okhttp:4.12.0") // used for the relay/WebSocket fallback path
}
