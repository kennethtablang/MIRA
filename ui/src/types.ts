// Mirrors the server DTOs (camelCase JSON, enums as strings).

export type ServerState = 'Stopped' | 'Starting' | 'Running' | 'Stopping' | 'Error'
export type StorageAvailability =
  | 'NotConfigured'
  | 'Available'
  | 'VolumeMissing'
  | 'FolderMissing'
  | 'IdentityMismatch'
  | 'NotWritable'
export type VolumeKind = 'Unknown' | 'Fixed' | 'Removable' | 'Network' | 'Optical' | 'Ram'
export type DevicePlatform = 'Unknown' | 'Android' | 'iOS' | 'Other'
export type DeviceStatus = 'Active' | 'Revoked'
export type FileCategory = 'Other' | 'Photo' | 'Video' | 'Audio' | 'Document'
export type UploadOutcome = 'Completed' | 'CompletedDuplicate' | 'Failed' | 'Cancelled' | 'Expired'
export type PairingState = 'Pending' | 'Completed' | 'Expired' | 'Cancelled'

export interface Problem {
  title?: string
  detail?: string
  status?: number
  code?: string
  correlationId?: string
}

export interface StorageStatus {
  availability: StorageAvailability
  message: string
  destinationId: string | null
  rootPath: string | null
  volumeLabel: string | null
  driveLetter: string | null
  totalBytes: number | null
  freeBytes: number | null
  isLowSpace: boolean
  checkedAt: string
  isAvailable: boolean
}

export interface ConnectionInfo {
  serverName: string
  addresses: string[]
  port: number
  certificateSha256: string
}

export interface ServerStatus {
  version: string
  startedAt: string
  dataDirectory: string
  deviceApi: {
    state: ServerState
    port: number
    error: string | null
    startedAt: string | null
    connection: ConnectionInfo
  }
  storage: StorageStatus
  update: UpdateStatus
}

export type UpdateState = 'Disabled' | 'Idle' | 'Checking' | 'UpToDate' | 'Available' | 'Downloading' | 'Installing' | 'Failed'

export interface UpdateStatus {
  state: UpdateState
  currentVersion: string
  availableVersion: string | null
  notes: string | null
  sizeBytes: number | null
  progress: number
  error: string | null
  checkedAt: string | null
  autoCheck: boolean
  lastResult: { succeeded: boolean; message: string } | null
}

export interface Volume {
  identifier: string
  driveLetter: string | null
  label: string | null
  fileSystem: string | null
  kind: VolumeKind
  totalBytes: number
  freeBytes: number
  isReady: boolean
  isSystemVolume: boolean
  isSelected: boolean
}

export interface Destination {
  isConfigured: boolean
  id: string | null
  volumeIdentifier: string | null
  volumeLabel: string | null
  driveLetter: string | null
  relativeRoot: string | null
  status: StorageStatus
}

export interface PairingCreated {
  id: string
  code: string
  expiresAt: string
  qrPayload: string
  connection: ConnectionInfo
}

export interface PairingStatus {
  id: string
  state: PairingState
  expiresAt: string
  deviceId: string | null
  deviceName: string | null
}

export interface Device {
  id: string
  name: string
  platform: DevicePlatform
  status: DeviceStatus
  registeredAt: string
  lastSeenAt: string | null
  revokedAt: string | null
  isOnline: boolean
  backupCount: number
}

export interface Paged<T> {
  items: T[]
  page: number
  pageSize: number
  totalCount: number
  hasMore: boolean
}

export interface BackupItem {
  backupId: string
  fileId: string
  name: string
  sizeBytes: number
  mimeType: string
  category: FileCategory
  deviceId: string
  deviceName: string
  originalCreatedAt: string | null
  uploadedAt: string
  isFavorite: boolean
  deletedAt: string | null
}

export interface Album {
  id: string
  name: string
  count: number
  deviceId: string
  deviceName: string
  createdAt: string
  coverFileId: string | null
}

export interface ExportProgress {
  folder: string | null
  copied: number
  already: number
  failedCount: number
  failed: string[]
  run: Integrity['run']
}

export interface MatchingFiles {
  backupIds: string[]
  deviceIds: string[]
}

export interface Integrity {
  run: { running: boolean; checked: number; total: number; startedAt: string | null; finishedAt: string | null; message: string | null }
  healthy: number
  notChecked: number
  missing: number
  damaged: number
  oldestCheck: string | null
  problems: {
    fileId: string
    backupId: string | null
    name: string
    relativePath: string
    deviceName: string | null
    sizeBytes: number
    health: 'Missing' | 'Damaged'
    checkedAt: string | null
    hasCopy: boolean
  }[]
}

export interface Mirror {
  isConfigured: boolean
  volumeLabel: string | null
  driveLetter: string | null
  rootPath: string | null
  isAvailable: boolean
  message: string | null
  copied: number
  pending: number
  pendingBytes: number
  completedAt: string | null
  canTakeOver: boolean
  run: Integrity['run']
}

export interface TimelineMonth {
  year: number
  month: number
  count: number
}

export interface ImportStatus {
  folder: string | null
  media: { files: number; bytes: number }
  all: { files: number; bytes: number }
  added: number
  already: number
  failedCount: number
  failed: string[]
  run: Integrity['run']
}

export interface RecoveryPoint {
  volumeIdentifier: string
  driveLetter: string | null
  volumeLabel: string | null
  folder: string
  name: string
  savedAt: string
  files: number
  devices: number
  lastBackupAt: string | null
}

export interface AttentionItem {
  key: string
  level: 'Warning' | 'Problem'
  title: string
  text: string
  page: string
}

export interface Usage {
  categories: { category: BackupItem['category']; files: number; bytes: number }[]
  devices: { deviceId: string; name: string; files: number; bytes: number }[]
  largest: { fileId: string; backupId: string; name: string; deviceName: string; category: BackupItem['category']; sizeBytes: number }[]
  trashBytes: number
  monthlyBytes: number | null
}

export interface FileDetails {
  path: string
  mimeType: string
  uploadedAt: string
  modifiedAt: string | null
  health: 'Unknown' | 'Healthy' | 'Damaged' | 'Missing'
  verifiedAt: string | null
  copiedAt: string | null
  albums: string[]
  media: { camera: string | null; width: number | null; height: number | null; seconds: number | null } | null
}

export interface DesktopSettings {
  notifications: boolean
  keepRunning: boolean
  startWithWindows: boolean
}

export interface HistoryItem {
  id: number
  deviceId: string
  deviceName: string
  uploadId: string | null
  fileId: string | null
  fileName: string
  sizeBytes: number
  startedAt: string
  finishedAt: string
  outcome: UploadOutcome
  errorCode: string | null
}

export interface Stats {
  fileCount: number
  totalBytes: number
  backupCount: number
  deviceCount: number
  trashCount: number
}
