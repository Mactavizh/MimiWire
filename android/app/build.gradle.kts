plugins {
    id("com.android.application") version "8.13.2"
    id("org.jetbrains.kotlin.android") version "2.2.21"
    id("org.jetbrains.kotlin.plugin.compose") version "2.2.21"
}

val releaseKeystoreRaw = providers.environmentVariable("MIMIWIRE_KEYSTORE_PATH").orNull?.trim().orEmpty()
val releaseStorePassword = providers.environmentVariable("MIMIWIRE_KEYSTORE_PASS").orNull?.trim().orEmpty()
val releaseKeyAlias = providers.environmentVariable("MIMIWIRE_KEY_ALIAS").orNull?.trim().orEmpty()
val releaseKeyPassword = providers.environmentVariable("MIMIWIRE_KEY_PASS").orNull?.trim().orEmpty()
val anyReleaseSigningVar = listOf(releaseKeystoreRaw, releaseStorePassword, releaseKeyAlias, releaseKeyPassword).any { it.isNotEmpty() }
val allReleaseSigningVars = listOf(releaseKeystoreRaw, releaseStorePassword, releaseKeyAlias, releaseKeyPassword).all { it.isNotEmpty() }
if (anyReleaseSigningVar && !allReleaseSigningVars) {
    throw GradleException("Incomplete release signing configuration: set all of MIMIWIRE_KEYSTORE_PATH, MIMIWIRE_KEYSTORE_PASS, MIMIWIRE_KEY_ALIAS, and MIMIWIRE_KEY_PASS.")
}
val releaseKeystore = if (allReleaseSigningVars) {
    rootProject.file(releaseKeystoreRaw).also {
        if (!it.isFile) throw GradleException("MIMIWIRE_KEYSTORE_PATH does not point to an existing file: $releaseKeystoreRaw")
    }
} else null
val hasReleaseSigning = releaseKeystore != null

android {
    namespace = "com.mimiwire.app"
    compileSdk = 36
    buildToolsVersion = "36.1.0"
    ndkVersion = "28.2.13676358"

    defaultConfig {
        applicationId = "com.mimiwire.app"
        minSdk = 30
        targetSdk = 36
        versionCode = 5
        versionName = "1.0.0"
        ndk { abiFilters += "arm64-v8a" }
    }

    signingConfigs {
        if (hasReleaseSigning) {
            create("release") {
                storeFile = releaseKeystore
                storePassword = releaseStorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
            }
        }
    }
    buildTypes {
        release {
            if (hasReleaseSigning) signingConfig = signingConfigs.getByName("release")
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
        }
    }

    externalNativeBuild {
        cmake {
            path = file("src/main/cpp/CMakeLists.txt")
            version = "3.31.6"
        }
    }
    buildFeatures { compose = true; buildConfig = true }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    testOptions.unitTests.all {
        it.systemProperty("mimiwire.vectors", rootProject.file("../tests/golden/protocol_vectors.json").absolutePath)
    }
}

kotlin {
    jvmToolchain(21)
    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
}

dependencies {
    implementation(platform("androidx.compose:compose-bom:2025.10.01"))
    implementation("androidx.activity:activity-compose:1.11.0")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.ui:ui")
    testImplementation("junit:junit:4.13.2")
    implementation("com.google.code.gson:gson:2.11.0")
    implementation("com.google.zxing:core:3.5.3")
}
