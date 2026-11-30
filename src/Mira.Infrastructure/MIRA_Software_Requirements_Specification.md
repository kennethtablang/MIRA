# MIRA

## Software Requirements Specification (SRS)

**Document Version:** 1.1\
**Status:** Updated Requirements Baseline\
**System Type:** Self-hosted personal cloud storage and automatic backup
system\
**Target Desktop Platform:** Microsoft Windows 10/11 (x64)\
**Prepared:** November 30, 2026

------------------------------------------------------------------------

## 1. Introduction

### 1.1 Purpose

This document defines the functional requirements, non-functional
requirements, system architecture, interfaces, constraints, assumptions,
and acceptance criteria for **MIRA**.

MIRA is a self-hosted personal storage and automatic backup system.
It allows users to back up files from Android and iOS mobile devices to
storage drives connected to a Windows computer. The Windows computer
hosts the system's API and acts as the central server. The selected
internal or external drive stores the uploaded files.

The system is intended to provide a private alternative to third-party
cloud storage services. It does not require a public cloud hosting
provider for its core operation.

### 1.2 Product Vision

MIRA will allow users to preserve mobile-device storage space by
transferring selected files to a personally controlled storage server.
When the server is unavailable, mobile applications will retain pending
backup jobs and resume them when a connection becomes available, subject
to mobile operating-system background execution restrictions.

### 1.3 Objectives

The system shall:

1.  Provide a portable Windows desktop application that can be copied to a folder or removable drive and launched without a traditional installation process.
2.  Detect available storage drives and allow the user to select a
    storage destination.
3.  Receive and store files uploaded from authorized mobile devices.
4.  Support automatic photo and video backup.
5.  Support manual import or sharing of documents and other supported
    files.
6.  Maintain a persistent upload queue on mobile devices.
7.  Detect server and storage availability.
8.  Verify uploaded file integrity and prevent unintended duplicate
    storage.
9.  Allow users to browse, search, download, and restore backed-up
    files.
10. Support secure access over a local network and, optionally, a
    private remote network.

### 1.4 Scope

#### In Scope

-   Portable Windows desktop application with a native application window.
-   ASP.NET Core Web API hosted in-process by the desktop application while it is running.
-   React + TypeScript user interface displayed inside the desktop window using Microsoft Edge WebView2.
-   Windows drive discovery and storage destination management.
-   Local metadata database.
-   Android and iOS mobile applications.
-   Mobile photo and video backup.
-   Manual file import and sharing.
-   Upload queue, retry, and resumable upload capabilities.
-   Device registration, authentication, and revocation.
-   File browsing, searching, downloading, and restoration.
-   Local network connectivity.
-   Optional secure remote connectivity using a private VPN or
    mesh-network solution.
-   Storage and backup status monitoring.

#### Out of Scope for the Initial Release

-   Public multi-tenant cloud hosting.
-   Public user registration and social accounts.
-   Guaranteed instant background backup on iOS.
-   Unrestricted access to files belonging to other mobile applications.
-   Automatic backup of every application's private data.
-   Direct synchronization of arbitrary application databases.
-   Public file-sharing links accessible without authentication.
-   Artificial intelligence-based file classification.
-   RAID, hardware redundancy, or guaranteed protection against physical
    drive failure.
-   Replacement of a separate disaster-recovery backup.

### 1.5 Definitions and Acronyms

  -----------------------------------------------------------------------
  Term                                Definition
  ----------------------------------- -----------------------------------
  MIRA                                Memory Intelligence and Retrieval Assistant; the complete personal storage and automatic backup system.

  Server                              The Windows computer hosting the
                                      MIRA API and background
                                      services.

  Client                              An authorized Android or iOS
                                      application connecting to the
                                      server.

  Storage Volume                      A mounted internal or external
                                      storage volume recognized by
                                      Windows.

  Storage Destination                 The selected volume and directory
                                      where uploaded files are stored.

  Backup Job                          A file or group of files scheduled
                                      for upload.

  Upload Queue                        A persistent list of pending,
                                      active, failed, or completed backup
                                      jobs.

  Device Pairing                      The process of authorizing a mobile
                                      device to access the server.

  Resumable Upload                    An upload process that can continue
                                      from previously received data after
                                      interruption.

  Hash                                A calculated file fingerprint used
                                      to verify integrity and identify
                                      duplicate content.

  LAN                                 Local Area Network.

  VPN                                 Virtual Private Network.

  API                                 Application Programming Interface.

  SRS                                 Software Requirements
                                      Specification.
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 2. Overall Description

### 2.1 Product Perspective

MIRA consists of three primary applications or components:

1.  **MIRA Portable Desktop Application** --- a Windows desktop executable that displays the user interface, starts and hosts the ASP.NET Core API, manages storage, processes uploads, and maintains metadata.
2.  **MIRA Mobile Application** --- allows authorized Android and iOS devices to back up and retrieve files.

The MIRA desktop application hosts the API and is the authoritative destination for backed-up files while it is running.
The mobile applications maintain their own local backup queues so that
files can wait safely when the server cannot be reached.

### 2.2 High-Level Architecture

```text
+---------------------------------------------------------------+
|                 ANDROID / iOS MOBILE APPS                     |
|  Media discovery | Persistent queue | Upload / retry | Restore |
+-------------------------------+-------------------------------+
                                | HTTPS over LAN / private VPN
                                |
+-------------------------------v-------------------------------+
|                 WINDOWS COMPUTER                              |
|                                                               |
|  +---------------------------------------------------------+  |
|  |             MIRA PORTABLE DESKTOP APP              |  |
|  |                                                         |  |
|  |  Native Windows Window (WPF)                             |  |
|  |       |                                                 |  |
|  |       +-- WebView2 hosting React + TypeScript UI         |  |
|  |                                                         |  |
|  |  ASP.NET Core / Kestrel API (same application process)   |  |
|  |       |                                                 |  |
|  |       +-- Application services and background tasks      |  |
|  |       +-- Storage and volume manager                     |  |
|  |       +-- SQLite metadata database                       |  |
|  +---------------------------------------------------------+  |
|                                                               |
|  Separate selected HDD / SSD: actual backup file contents    |
+---------------------------------------------------------------+
```

The desktop executable is the application entry point. Launching it opens
a normal Windows window and starts the embedded API and required background
processing. The React interface is rendered inside the window through
WebView2; it is not opened as a separate browser window. The API remains
available to paired mobile devices only while MIRA is running and the
computer is awake, connected, and reachable.

The initial release does not install a Windows Service. Minimizing the
window may keep MIRA running; choosing Exit closes the desktop
application and gracefully stops the API and background processing. A
future optional tray mode may be added, but it must be explicitly enabled
and must clearly indicate that the server is still running.

### 2.3 User Classes

  -----------------------------------------------------------------------
  User Class              Description             Main Responsibilities
  ----------------------- ----------------------- -----------------------
  Server Owner            Person who installs and Configures storage,
                          configures MIRA on pairs devices, manages
                          Windows.                access, and monitors
                                                  the server.

  Authorized Mobile User  Person using a paired   Configures backup,
                          Android or iOS device.  uploads files, browses
                                                  backups, and restores
                                                  files.

  System Administrator    The owner or designated Updates software,
                          person responsible for  reviews logs, manages
                          system maintenance.     recovery, and
                                                  troubleshoots the
                                                  server.
  -----------------------------------------------------------------------

The initial release may support a single owner and multiple authorized
devices. Multi-user accounts with separate private storage spaces are
not required unless added to a later release.

### 2.4 Operating Environment

#### Windows Desktop Host

-   Windows 10 or Windows 11, 64-bit, subject to WebView2 and .NET 10 compatibility.
-   .NET 10 desktop application using WPF as the native Windows window host.
-   ASP.NET Core Web API hosted in-process using Kestrel.
-   Microsoft Edge WebView2 Runtime for rendering the React interface.
-   Self-contained Windows x64 publish output so the .NET runtime does not need to be installed separately.
-   SQLite database.
-   Internal or external HDD/SSD.
-   Network connection for client access.

#### Android

-   Android version to be finalized during implementation based on the
    selected .NET MAUI and Android SDK versions.
-   Permissions for photos, videos, and user-selected files.
-   Background work using Android-supported scheduling mechanisms.

#### iOS

-   iOS version to be finalized during implementation based on the
    selected .NET MAUI and Apple SDK versions.
-   Photos framework permissions.
-   Files/document picker integration.
-   Background upload mechanisms supported by iOS.

### 2.5 Design and Implementation Constraints

1.  The Windows computer is the primary server and must be powered on, awake, running MIRA, and reachable for uploads to complete.
2.  MIRA shall be distributed as a portable folder-based application. The owner shall be able to copy the published application folder to a supported Windows computer and launch its executable without running a traditional installer.
3.  The desktop window, embedded API, and required background processing shall run under one application lifecycle. The initial release shall not require a separately installed Windows Service.
4.  The external storage drive must remain connected and mounted for
    files to be written to it.
5.  Windows drive letters may change; storage identification must not
    depend solely on a drive letter.
6.  Android and iOS restrict background execution and access to files
    owned by other applications.
7.  iOS does not guarantee continuous or immediate background execution
    for an ordinary application.
8.  Remote access must be protected. The API must not be exposed
    directly to the public internet without appropriate security
    controls.
9.  The system must distinguish between file metadata stored in SQLite
    and actual file contents stored on the selected volume.
10. The initial release is designed for personal or small-scale use, not
    high-availability enterprise storage.

### 2.6 Portable Deployment and Data Location

- The application shall be published as a self-contained Windows x64 folder. The owner can copy the folder to another supported Windows computer and run MIRA.exe without a traditional installation wizard.
- The initial release shall not register a Windows Service, create a mandatory system-wide installation, or require administrator privileges for ordinary launch. Firewall permission may require user approval to allow mobile devices to connect.
- The default application data directory shall be a dedicated `Data` folder alongside the executable when that location is writable. The owner may configure an alternate data directory. The application shall display the active data path.
- SQLite metadata, settings, logs, and temporary upload data shall be kept separate from the selected backup-content directory. The selected HDD/SSD stores the actual backed-up files.
- Updates shall replace application binaries without overwriting or deleting the Data directory or user backup files. The application shall warn the owner to close MIRA before replacing files.
- The application shall detect an unavailable or non-writable data directory and fail safely rather than silently creating a new database elsewhere.
- The application shall use a configurable local API port and detect port conflicts before reporting that the server is running.
- WebView2 is a desktop UI dependency. The deployment shall document its requirement and provide a clear diagnostic if the WebView2 Runtime is unavailable; whether to bundle a fixed runtime or rely on the Evergreen Runtime will be finalized during implementation.

### 2.7 Assumptions and Dependencies

-   The user owns or has permission to use the Windows computer and
    storage devices.
-   The Windows computer has sufficient CPU, memory, disk space, and
    network connectivity.
-   The mobile user grants the required permissions.
-   The mobile application can retain pending backup information
    locally.
-   A supported network path exists between the mobile device and the
    Windows server.
-   Remote access, when required, is configured through a private VPN or
    equivalent secure networking solution.
-   The user understands that a single external drive is not a
    substitute for a second backup copy.

------------------------------------------------------------------------

## 3. Functional Requirements

Requirements are assigned identifiers for traceability and testing.
**Priority** is classified as Must Have (M), Should Have (S), or Could
Have (C) for the planned initial product.

### 3.1 Portable Desktop Application and Server Lifecycle

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-SRV-001              The system shall be     M
                          distributed as a        
                          portable application    
                          folder that can be      
                          copied to a supported   
                          Windows computer and   
                          launched without a      
                          traditional installer. 

  FR-SRV-002              The portable folder     M
                          shall include a         
                          self-contained Windows 
                          x64 executable and its  
                          required application   
                          files. The .NET runtime
                          shall not need to be    
                          installed separately.  

  FR-SRV-003              Launching MIRA.exe M
                          shall open the native   
                          Windows desktop window 
                          and start the embedded 
                          ASP.NET Core API.       

  FR-SRV-004              The desktop application M
                          shall host the API and  
                          required background   
                          processing within the  
                          same application       
                          lifecycle.              

  FR-SRV-005              The desktop window shall M
                          display server status:  
                          Starting, Running,     
                          Stopped, or Error.      

  FR-SRV-006              The owner shall be able M
                          to stop and restart the 
                          embedded server through
                          authorized controls.   

  FR-SRV-007              Choosing Exit shall     M
                          gracefully stop        
                          background processing 
                          and the API, release   
                          resources, and close   
                          the application.      

  FR-SRV-008              Minimizing the window  S
                          shall not stop the API.
                          The application shall 
                          clearly indicate when  
                          it remains active.    

  FR-SRV-009              The application shall  M
                          record significant    
                          startup, shutdown, and
                          runtime errors in      
                          application logs.     

  FR-SRV-010              The application shall  M
                          prevent or warn about  
                          launching a second    
                          instance that would   
                          attempt to use the    
                          same data directory   
                          and API port.         
  -----------------------------------------------------------------------

### 3.2 Drive Detection and Storage Management

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-STO-001              The system shall        M
                          enumerate available     
                          Windows storage         
                          volumes.                

  FR-STO-002              The system shall        M
                          display the volume      
                          label, drive letter,    
                          total capacity,         
                          available capacity, and 
                          volume type when        
                          available.              

  FR-STO-003              The owner shall be able M
                          to select a storage     
                          volume and destination  
                          directory for uploaded  
                          files.                  

  FR-STO-004              The system shall        M
                          validate that the       
                          selected destination is 
                          writable before         
                          enabling backup.        

  FR-STO-005              The system shall        M
                          persist the selected    
                          storage destination     
                          across application and  
                          computer restarts.      

  FR-STO-006              The system shall        M
                          identify the selected   
                          volume using a stable   
                          volume identifier where 
                          available, rather than  
                          relying only on its     
                          drive letter.           

  FR-STO-007              The system shall detect M
                          when the selected       
                          storage volume becomes  
                          unavailable.            

  FR-STO-008              The system shall pause  M
                          new file writes when    
                          the selected storage    
                          volume is unavailable.  

  FR-STO-009              The system shall notify M
                          the owner when the      
                          selected volume is      
                          disconnected,           
                          read-only, or otherwise 
                          unavailable.            

  FR-STO-010              The system shall detect M
                          available storage       
                          capacity before         
                          accepting or finalizing 
                          an upload.              

  FR-STO-011              The system shall allow  S
                          the owner to change the 
                          storage destination     
                          through an authorized   
                          operation.              

  FR-STO-012              The system shall not    M
                          silently redirect       
                          uploads to the Windows  
                          system drive when the   
                          selected destination is 
                          unavailable.            

  FR-STO-013              The system shall        S
                          display storage         
                          utilization and         
                          remaining capacity.     

  FR-STO-014              The system shall        S
                          provide a configurable  
                          low-storage threshold   
                          and notify the owner    
                          when it is reached.     
  -----------------------------------------------------------------------

### 3.3 Device Registration and Authentication

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-AUT-001              The system shall        M
                          provide an              
                          owner-controlled device 
                          pairing process.        

  FR-AUT-002              The desktop dashboard   M
                          shall generate a        
                          time-limited pairing    
                          code or QR code.        

  FR-AUT-003              The mobile application  M
                          shall be able to scan   
                          or enter the pairing    
                          information.            

  FR-AUT-004              The server shall        M
                          validate pairing        
                          information before      
                          registering a device.   

  FR-AUT-005              The server shall assign M
                          a unique device         
                          identifier to each      
                          registered device.      

  FR-AUT-006              The server shall        M
                          authenticate requests   
                          from registered         
                          devices.                

  FR-AUT-007              The owner shall be able M
                          to view registered      
                          devices and their       
                          connection or last-seen 
                          status.                 

  FR-AUT-008              The owner shall be able M
                          to revoke a device's    
                          access.                 

  FR-AUT-009              The server shall reject M
                          requests from revoked   
                          or unregistered         
                          devices.                

  FR-AUT-010              The system shall store  M
                          mobile authentication   
                          credentials using       
                          platform-appropriate    
                          secure storage.         
  -----------------------------------------------------------------------

### 3.4 Automatic Backup and File Discovery

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-BKP-001              The mobile application  M
                          shall allow the user to 
                          enable or disable       
                          automatic backup.       

  FR-BKP-002              The Android application M
                          shall be able to        
                          discover eligible       
                          photos and videos       
                          through supported       
                          Android media APIs and  
                          permissions.            

  FR-BKP-003              The iOS application     M
                          shall be able to access 
                          eligible photos and     
                          videos through          
                          supported Photos        
                          framework APIs and      
                          permissions.            

  FR-BKP-004              The mobile application  M
                          shall identify files    
                          that have not yet been  
                          successfully backed up  
                          by that device.         

  FR-BKP-005              The mobile application  S
                          shall allow the user to 
                          select which media      
                          categories are included 
                          in automatic backup.    

  FR-BKP-006              The mobile application  M
                          shall support manual    
                          selection and upload of 
                          user-accessible files.  

  FR-BKP-007              The mobile application  S
                          shall support files     
                          shared or exported to   
                          it through the          
                          operating system's      
                          sharing mechanisms,     
                          where supported.        

  FR-BKP-008              The system shall retain M
                          the original file       
                          contents during backup. 

  FR-BKP-009              The system shall        M
                          preserve available      
                          original filename, file 
                          size, media type, and   
                          creation date metadata. 

  FR-BKP-010              The system shall not    M
                          assume that it can      
                          access every            
                          application's private   
                          files or notes          
                          database.               

  FR-BKP-011              The application shall   S
                          provide a manual backup 
                          or scan action.         

  FR-BKP-012              The mobile application  M
                          shall communicate       
                          permission problems and 
                          provide instructions    
                          for enabling required   
                          access.                 
  -----------------------------------------------------------------------

### 3.5 Upload Queue and Transfer Management

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-UPL-001              The mobile application  M
                          shall maintain a        
                          persistent local upload 
                          queue.                  

  FR-UPL-002              The queue shall track   M
                          each file's status:     
                          Pending, Uploading,     
                          Paused, Failed, or      
                          Completed.              

  FR-UPL-003              The mobile application  M
                          shall check server      
                          reachability before     
                          starting an upload.     

  FR-UPL-004              When the server is      M
                          unreachable, the        
                          application shall       
                          display a clear         
                          connection error and    
                          retain pending jobs.    

  FR-UPL-005              The mobile application  M
                          shall retry eligible    
                          failed or pending jobs  
                          when connectivity       
                          returns and background  
                          execution is permitted. 

  FR-UPL-006              The application shall   S
                          display per-file upload 
                          progress where transfer 
                          information is          
                          available.              

  FR-UPL-007              The system shall        M
                          support large-file      
                          uploads using chunked   
                          or resumable transfer.  

  FR-UPL-008              The server shall track  M
                          received upload chunks  
                          and prevent incomplete  
                          files from being        
                          treated as completed    
                          backups.                

  FR-UPL-009              The server shall verify M
                          the completed file      
                          using a cryptographic   
                          hash such as SHA-256.   

  FR-UPL-010              The server shall return M
                          a successful completion 
                          response only after the 
                          file has been written   
                          and verified according  
                          to the upload protocol. 

  FR-UPL-011              The mobile application  M
                          shall mark a file as    
                          backed up only after    
                          receiving the server's  
                          successful completion   
                          confirmation.           

  FR-UPL-012              The system shall        S
                          support configurable    
                          Wi-Fi-only backup.      

  FR-UPL-013              The system shall        C
                          support configurable    
                          charging-only backup    
                          where the operating     
                          system permits it.      

  FR-UPL-014              The mobile application  S
                          shall allow the user to 
                          pause and resume        
                          eligible uploads.       

  FR-UPL-015              The system shall        S
                          prevent concurrent      
                          upload jobs from        
                          exceeding configured    
                          limits.                 

  FR-UPL-016              The system shall handle M
                          interrupted uploads     
                          without creating a      
                          false completed record. 
  -----------------------------------------------------------------------

### 3.6 Duplicate Detection and File Organization

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-FIL-001              The server shall        M
                          calculate or validate a 
                          SHA-256 hash for        
                          completed uploaded      
                          files.                  

  FR-FIL-002              The system shall detect M
                          files with matching     
                          content hashes.         

  FR-FIL-003              The system shall apply  S
                          a defined duplicate     
                          policy, such as reusing 
                          an existing stored      
                          object while retaining  
                          separate device backup  
                          records.                

  FR-FIL-004              The system shall        S
                          organize files by       
                          device, category, and   
                          date using a            
                          configurable folder     
                          structure.              

  FR-FIL-005              The system shall        M
                          preserve original       
                          filenames in metadata.  

  FR-FIL-006              The system shall avoid  M
                          overwriting an existing 
                          file merely because     
                          another file has the    
                          same name.              

  FR-FIL-007              The system shall store  M
                          file metadata           
                          separately from the     
                          physical file contents. 

  FR-FIL-008              The system shall record M
                          the physical storage    
                          location of each stored 
                          file.                   
  -----------------------------------------------------------------------

### 3.7 File Browsing, Search, Download, and Restore

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-MGT-001              The mobile application  M
                          shall display files     
                          backed up by the        
                          currently authorized    
                          device or account.      

  FR-MGT-002              The desktop dashboard   S
                          shall provide a view of 
                          stored files and their  
                          metadata.               

  FR-MGT-003              The system shall        S
                          support filtering by    
                          device, file category,  
                          and date.               

  FR-MGT-004              The system shall        S
                          support searching by    
                          filename.               

  FR-MGT-005              The mobile application  M
                          shall allow users to    
                          download or restore     
                          selected backed-up      
                          files.                  

  FR-MGT-006              The system shall verify M
                          that the requested      
                          stored file exists and  
                          is accessible before    
                          starting a download.    

  FR-MGT-007              The system shall record S
                          download or restore     
                          errors in appropriate   
                          logs.                   

  FR-MGT-008              The system shall        M
                          require authorization   
                          before allowing a file  
                          to be downloaded.       

  FR-MGT-009              The system shall not    M
                          automatically delete a  
                          mobile original after   
                          backup in the initial   
                          release.                
  -----------------------------------------------------------------------

### 3.8 Server Connectivity and Monitoring

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-CON-001              The server shall expose M
                          a health-check endpoint 
                          for authorized or       
                          appropriately limited   
                          connectivity checks.    

  FR-CON-002              The mobile application  M
                          shall display whether   
                          the server is           
                          reachable.              

  FR-CON-003              The mobile application  M
                          shall distinguish       
                          server unavailability   
                          from storage            
                          unavailability where    
                          the server can report   
                          that information.       

  FR-CON-004              The system shall        M
                          support connections     
                          over the same local     
                          network.                

  FR-CON-005              The system should       S
                          support secure remote   
                          connectivity through a  
                          private VPN or          
                          equivalent solution.    

  FR-CON-006              The system shall not    M
                          require a public domain 
                          name for local-network  
                          operation.              

  FR-CON-007              The system shall        S
                          display the configured  
                          server address and      
                          connection              
                          instructions.           

  FR-CON-008              The system shall detect S
                          changes that make the   
                          configured server       
                          endpoint unreachable    
                          and provide a way to    
                          update connection       
                          settings.               
  -----------------------------------------------------------------------

### 3.9 Notifications and Reporting

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-NOT-001              The mobile application  S
                          shall notify the user   
                          when a backup           
                          completes, subject to   
                          notification            
                          permissions and         
                          platform restrictions.  

  FR-NOT-002              The mobile application  S
                          shall notify the user   
                          when backup jobs fail   
                          or remain pending for   
                          an extended period.     

  FR-NOT-003              The desktop dashboard   S
                          shall display the       
                          number of backed-up     
                          files and total stored  
                          data.                   

  FR-NOT-004              The desktop dashboard   S
                          shall display recent    
                          upload activity.        

  FR-NOT-005              The desktop dashboard   M
                          shall display server,   
                          drive, and storage      
                          errors.                 

  FR-NOT-006              The system shall        M
                          maintain an upload      
                          history containing      
                          timestamps, device      
                          identifiers, file       
                          information, and result 
                          status.                 
  -----------------------------------------------------------------------

### 3.10 Administration and Recovery

  -----------------------------------------------------------------------
  ID                      Functional Requirement  Priority
  ----------------------- ----------------------- -----------------------
  FR-ADM-001              The owner shall be able M
                          to configure server     
                          settings through the    
                          desktop dashboard.      

  FR-ADM-002              The system shall        S
                          provide a way to export 
                          or back up its metadata 
                          database.               

  FR-ADM-003              The system shall        S
                          provide a documented    
                          recovery process for    
                          restoring metadata from 
                          a valid database        
                          backup.                 

  FR-ADM-004              The system shall        M
                          provide diagnostic logs 
                          for troubleshooting.    

  FR-ADM-005              The system shall        M
                          support orderly         
                          shutdown and recovery   
                          after an unexpected     
                          restart.                

  FR-ADM-006              The system shall clean  S
                          up abandoned temporary  
                          upload data according   
                          to a safe retention     
                          policy.                 
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 4. Non-Functional Requirements

### 4.1 Performance

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-PER-001             The server shall accept At least 3 simultaneous
                          multiple authorized     mobile clients in the
                          client connections.     initial test
                                                  environment.

  NFR-PER-002             The server shall        A configurable initial
                          support large files     test file size of at
                          through chunked or      least 5 GB, subject to
                          resumable upload.       available disk space
                                                  and client limits.

  NFR-PER-003             The server shall avoid  Stream or process
                          loading an entire large upload data in bounded
                          file into memory during buffers.
                          upload.                 

  NFR-PER-004             The desktop dashboard   Target response within
                          shall display basic     3 seconds on a
                          server status promptly. functioning local
                                                  server.

  NFR-PER-005             The API shall paginate  Configurable page size;
                          file-list and history   no requirement to load
                          results.                the entire library at
                                                  once.

  NFR-PER-006             Upload throughput shall Verified through
                          be limited primarily by representative LAN
                          network and storage     upload tests.
                          hardware rather than    
                          unnecessary application 
                          buffering.              
  -----------------------------------------------------------------------

### 4.2 Reliability and Availability

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-REL-001             The embedded API and    Minimizing the desktop
                          background processing window shall not stop
                          shall remain active    the server; choosing
                          while the desktop app  Exit shall stop it
                          is minimized.          gracefully.

  NFR-REL-002             The application shall  After an unexpected
                          recover safely after   application or computer
                          an unexpected exit or restart, no incomplete
                          computer restart.      upload shall be reported
                                                  as completed.

  NFR-REL-003             Pending mobile upload   Queue state remains
                          jobs shall survive      available after
                          application restarts.   force-close and
                                                  restart, subject to OS
                                                  data-retention
                                                  behavior.

  NFR-REL-004             The system shall not    Verified by
                          report a file as backed interruption and
                          up before successful    failure tests.
                          server confirmation.    

  NFR-REL-005             The system shall pause  No silent fallback to
                          or reject writes when   another volume.
                          the configured storage  
                          volume is unavailable.  

  NFR-REL-006             The system shall use    A partially written
                          safe temporary-file and file shall not appear
                          finalization            as a completed backup.
                          procedures.             

  NFR-REL-007             The system shall make   Retrying the same
                          upload retries          upload shall not create
                          idempotent where        uncontrolled duplicate
                          practical.              records or corrupt
                                                  data.
  -----------------------------------------------------------------------

### 4.3 Security

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-SEC-001             Network communication   No production upload
                          containing credentials  over unencrypted HTTP.
                          or file data shall use  
                          HTTPS.                  

  NFR-SEC-002             The server shall        Unauthenticated
                          require authentication  protected requests are
                          for protected API       rejected.
                          operations.             

  NFR-SEC-003             The server shall        Revoked devices cannot
                          authorize each request  access protected
                          against the registered  resources.
                          device or user.         

  NFR-SEC-004             Pairing codes shall be  Expired or previously
                          time-limited and        consumed codes are
                          single-use where        rejected.
                          feasible.               

  NFR-SEC-005             Mobile credentials      Credentials are not
                          shall be stored using   stored as plain text in
                          Android Keystore-backed application
                          secure storage or iOS   preferences.
                          Keychain-backed secure  
                          storage through         
                          supported platform      
                          facilities.             

  NFR-SEC-006             The server shall        Client-supplied paths
                          validate file paths and cannot write outside
                          prevent path traversal. the configured storage
                                                  root.

  NFR-SEC-007             The server shall        Invalid or excessive
                          validate file size,     requests are rejected
                          upload identifiers, and safely.
                          permitted request       
                          parameters.             

  NFR-SEC-008             The API shall apply     Excessive requests are
                          request limits and rate throttled or rejected.
                          limits appropriate to   
                          the deployment.         

  NFR-SEC-009             The system shall avoid  Administrative
                          exposing administrative operations require
                          endpoints to untrusted  authorization and
                          networks.               protected connectivity.

  NFR-SEC-010             Sensitive               Log review reveals no
                          authentication data     passwords, tokens, or
                          shall not be written to pairing secrets.
                          ordinary application    
                          logs.                   

  NFR-SEC-011             The system shall        Revocation takes effect
                          provide a way to revoke on subsequent protected
                          a registered device.    requests.

  NFR-SEC-012             The system shall        Owner is informed that
                          document the risks of   drive failure can
                          storing all backups on  destroy the only stored
                          one physical drive.     copy.
  -----------------------------------------------------------------------

### 4.4 Usability

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-USA-001             The desktop dashboard   Owner can identify
                          shall present server    server and drive
                          and storage status      availability without
                          clearly.                reading logs.

  NFR-USA-002             The mobile application  Pending, Uploading,
                          shall show              Completed, Failed, and
                          understandable backup   Offline states are
                          states.                 distinguishable.

  NFR-USA-003             The pairing process     A first-time user can
                          shall provide clear     pair a device using the
                          instructions.           documented flow.

  NFR-USA-004             Errors shall include    For example,
                          actionable explanations distinguish server
                          where possible.         offline, permission
                                                  denied, and storage
                                                  unavailable.

  NFR-USA-005             Destructive actions     Device removal or any
                          shall require           future deletion feature
                          confirmation.           cannot be triggered
                                                  accidentally.
  -----------------------------------------------------------------------

### 4.5 Compatibility and Portability

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-CMP-001             The server shall        Verified on the
                          support Windows         documented Windows
                          environments meeting    versions.
                          the selected .NET       
                          runtime requirements.   

  NFR-CMP-002             The mobile solution     Compatibility matrix
                          shall support Android   documented before
                          and iOS versions        release.
                          selected for the        
                          release.                

  NFR-CMP-003             The storage layer shall NTFS is the primary
                          work with supported     tested file system;
                          Windows-mounted file    other formats require
                          systems.                validation.

  NFR-CMP-004             The API shall use       Client and server
                          documented, versioned   compatibility can be
                          endpoints.              managed across
                                                  releases.
  -----------------------------------------------------------------------

### 4.6 Maintainability and Extensibility

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-MNT-001             The solution shall      Components have defined
                          separate domain logic,  responsibilities and
                          application services,   dependencies.
                          infrastructure, API,    
                          and presentation        
                          concerns.               

  NFR-MNT-002             The system shall use    Core services are
                          dependency injection    testable and
                          for application         replaceable.
                          services.               

  NFR-MNT-003             The database schema     Schema changes are
                          shall support           versioned and
                          controlled migrations.  repeatable.

  NFR-MNT-004             Important application   Unit and integration
                          behavior shall be       tests cover critical
                          covered by automated    workflows.
                          tests.                  

  NFR-MNT-005             The API shall provide   Endpoints and
                          OpenAPI documentation   request/response
                          during development.     contracts are
                                                  discoverable.

  NFR-MNT-006             Logs shall include      Upload and error events
                          timestamps, severity,   can be traced.
                          and relevant            
                          correlation             
                          identifiers.            
  -----------------------------------------------------------------------

### 4.7 Privacy

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-PRI-001             File contents shall     No third-party cloud
                          remain on the user's    storage is used by
                          selected storage        default.
                          destination unless the  
                          user explicitly         
                          configures another      
                          destination.            

  NFR-PRI-002             The mobile application  Permission requests are
                          shall request only      contextual and
                          permissions needed for  documented.
                          enabled features.       

  NFR-PRI-003             The system shall        Users can understand
                          provide a clear         the backup scope.
                          explanation of what     
                          data is uploaded.       

  NFR-PRI-004             The system shall not    Original files remain
                          automatically delete    untouched by automatic
                          original mobile files   backup.
                          in the initial release. 

  NFR-PRI-005             Diagnostic logs shall   Logs contain
                          avoid unnecessary       operational metadata
                          personal file contents. rather than file
                                                  contents.
  -----------------------------------------------------------------------

### 4.8 Scalability and Storage Capacity

  -----------------------------------------------------------------------
  ID                      Non-Functional          Target / Acceptance
                          Requirement             Measure
  ----------------------- ----------------------- -----------------------
  NFR-SCL-001             The system shall        Storage capacity can be
                          support adding larger   expanded without
                          or additional storage   redesigning the API.
                          volumes through a       
                          controlled              
                          configuration process.  

  NFR-SCL-002             The file metadata model File lists use
                          shall support a growing pagination and indexed
                          library.                query fields.

  NFR-SCL-003             The system shall avoid  File transfers use
                          assuming that all files streaming or bounded
                          fit in memory.          chunks.

  NFR-SCL-004             The system shall report Upload is rejected or
                          insufficient storage    paused safely when
                          before finalizing an    capacity is inadequate.
                          upload.                 
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 5. External Interface Requirements

### 5.1 User Interfaces

#### Windows Desktop Application

The Windows interface shall be a normal native desktop window, not a browser tab or a separately launched browser window. The initial implementation shall use a WPF shell with Microsoft Edge WebView2 to host the React + TypeScript interface. The desktop application shall provide the following screens:

1.  **Overview Dashboard**
    -   Server status.
    -   Selected storage drive.
    -   Total and available storage.
    -   Number of registered devices.
    -   Total files and stored data.
    -   Recent upload activity.
2.  **Storage Management**
    -   Available drives.
    -   Drive capacity and free space.
    -   Selected storage destination.
    -   Storage availability and warnings.
    -   Change destination workflow.
3.  **Device Management**
    -   Generate pairing QR code.
    -   List registered devices.
    -   Show last-seen status.
    -   Revoke device access.
4.  **Backup Activity**
    -   Upload history.
    -   File name and source device.
    -   Upload time and result.
    -   Failed and incomplete upload details.
5.  **Settings**
    -   Start, stop, and restart controls for the embedded server.
    -   Minimize and Exit behavior.
    -   Network and API configuration.
    -   Storage warnings.
    -   Logging and maintenance settings.

#### Mobile Application

The mobile application shall provide:

1.  **Home / Backup Overview**
    -   Server connection status.
    -   Backup enabled/disabled state.
    -   Last successful backup.
    -   Pending upload count and size.
2.  **Backup Settings**
    -   Photo backup.
    -   Video backup.
    -   Wi-Fi-only setting.
    -   Charging preference where supported.
    -   Manual backup action.
3.  **Upload Queue**
    -   Pending files.
    -   Active uploads.
    -   Completed uploads.
    -   Failed uploads.
    -   Retry and pause actions where supported.
4.  **Backup Library**
    -   Browse backed-up files.
    -   Filter and search.
    -   Preview supported file types.
    -   Download or restore files.
5.  **Server Connection**
    -   Pairing and QR scanning.
    -   Server address.
    -   Connection test.
    -   Reconnection instructions.

### 5.2 Hardware Interfaces

-   Windows computer with supported storage interfaces.
-   USB-connected external HDD or SSD.
-   Internal Windows storage volume, if selected.
-   Android and iOS devices.
-   Wi-Fi router or other network equipment.

### 5.3 Software Interfaces

  -----------------------------------------------------------------------
  Interface                           Purpose
  ----------------------------------- -----------------------------------
  ASP.NET Core Web API                Communication between mobile
                                      clients and Windows server.

  SQLite                              Persistent server metadata.

  Entity Framework Core               Database access and migrations.

  Windows volume APIs / .NET storage  Discover and identify mounted
  facilities                          storage volumes.

  Android MediaStore and supported    Discover eligible photos and
  platform APIs                       videos.

  Android WorkManager / appropriate   Schedule eligible background backup
  background facilities               work.

  Apple Photos framework              Access authorized photo and video
                                      assets.

  Apple background URLSession         Perform supported background
  facilities                          transfers.

  OS file picker and sharing          Import user-selected documents and
  interfaces                          files.

  OpenAPI / Swagger                   API documentation and development
                                      testing.

  Private VPN or mesh networking      Optional secure remote
  software                            connectivity.
  -----------------------------------------------------------------------

### 5.4 Communication Interfaces

-   REST-based API communication over HTTPS.
-   JSON for metadata and control requests.
-   Binary or multipart/chunked transfer for file contents.
-   Health-check endpoint for server reachability.
-   Versioned API route prefix, such as `/api/v1/`.

------------------------------------------------------------------------

## 6. Data Requirements

### 6.1 Core Data Entities

The following entities are proposed for the initial database design.

  ----------------------------------------------------------------------------
  Entity                  Purpose                 Example Attributes
  ----------------------- ----------------------- ----------------------------
  ServerSetting           Stores server           Id, SettingKey, SettingValue
                          configuration.          

  StorageVolume           Records detected and    Id, VolumeIdentifier,
                          configured volumes.     DriveLetter, VolumeLabel,
                                                  FileSystem, IsAvailable

  StorageDestination      Defines the selected    Id, StorageVolumeId,
                          file storage root.      RootPath, IsPrimary,
                                                  CreatedAt

  Device                  Stores registered       Id, DeviceName, Platform,
                          mobile devices.         DeviceIdentifier, Status,
                                                  LastSeenAt

  DeviceCredential        Stores authentication   Id, DeviceId,
                          credential metadata.    CredentialHashOrReference,
                                                  ExpiresAt, RevokedAt

  PairingSession          Manages temporary       Id, PairingCodeHash,
                          pairing requests.       ExpiresAt, UsedAt

  StoredFile              Represents a completed  Id, OriginalName,
                          stored file.            StoredName, RelativePath,
                                                  SizeBytes, MimeType, Sha256,
                                                  CreatedAt

  DeviceBackup            Associates a file with  Id, DeviceId, StoredFileId,
                          a source device and     OriginalCreatedAt,
                          backup event.           UploadedAt

  UploadSession           Tracks a transfer in    Id, DeviceId, UploadId,
                          progress.               ExpectedSize, ReceivedSize,
                                                  Status, ExpiresAt

  UploadChunk             Tracks received chunks  Id, UploadSessionId,
                          when required.          ChunkIndex, SizeBytes, Hash

  UploadHistory           Records upload          Id, DeviceId, FileName,
                          outcomes.               StartedAt, CompletedAt,
                                                  Status, ErrorCode

  SystemLog               Records important       Id, Timestamp, Level,
                          system events.          EventType, Message,
                                                  CorrelationId
  ----------------------------------------------------------------------------

The exact schema shall be finalized during database design.
Authentication secrets should not be stored in plain text.

### 6.2 File Storage Rules

1.  File contents shall be stored on the configured storage volume.
2.  Database records shall contain relative paths where practical,
    rather than assuming a permanent drive letter.
3.  The server shall resolve the configured volume and storage root
    before writing or reading files.
4.  Temporary uploads shall be stored in a dedicated temporary
    directory.
5.  A file shall be moved or finalized into its permanent location only
    after successful receipt and validation.
6.  The system shall avoid overwriting files based only on filename.
7.  The server shall retain enough metadata to identify the source
    device and upload event.
8.  Database and file-storage consistency shall be considered during
    recovery.

### 6.3 Data Retention

-   Backed-up files shall be retained until the owner explicitly removes
    them through a future authorized deletion feature or deletes them
    outside the application.
-   Failed and abandoned temporary uploads may be removed according to a
    configurable cleanup policy.
-   Upload history retention shall be configurable in a later release.
-   Database backups should be stored separately from the primary
    database where practical.

------------------------------------------------------------------------

## 7. Business Rules

  -----------------------------------------------------------------------
  ID                                  Business Rule
  ----------------------------------- -----------------------------------
  BR-001                              Only paired and authorized devices
                                      may upload files to the server.

  BR-002                              The selected storage destination
                                      must be available and writable
                                      before a new upload can be
                                      finalized.

  BR-003                              If the server is offline, mobile
                                      backup jobs remain queued locally.

  BR-004                              If the selected storage volume is
                                      unavailable, the server shall not
                                      silently use another drive.

  BR-005                              A file is considered backed up only
                                      after successful server-side
                                      finalization and verification.

  BR-006                              An upload interrupted before
                                      completion shall not be presented
                                      as a completed backup.

  BR-007                              Duplicate content shall be detected
                                      using file hashes, but duplicate
                                      policy must preserve the
                                      relationship between devices and
                                      backup events.

  BR-008                              Automatic backup shall not delete
                                      the original mobile file in the
                                      initial release.

  BR-009                              The owner controls device
                                      registration and revocation.

  BR-010                              Remote access shall use a protected
                                      private network or another
                                      explicitly secured deployment.

  BR-011                              The server must be powered on,
                                      running, connected, and reachable
                                      for an upload to complete.

  BR-012                              The mobile operating system
                                      controls when background tasks can
                                      execute; MIRA cannot guarantee
                                      immediate background upload on
                                      every device.
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 8. Key Use Cases

### UC-001: Configure Storage Destination

**Primary Actor:** Server Owner

**Preconditions:** - The portable MIRA application folder is available on the Windows computer. - The owner can launch MIRA.exe. - At least one writable storage volume is connected.

**Main Flow:** 1. The owner launches MIRA.exe and the native desktop window opens. 2. The system
scans available storage volumes. 3. The system displays volume details
and available capacity. 4. The owner selects a volume and destination
directory. 5. The system checks that the destination is writable. 6. The
owner confirms the selection. 7. The system saves the storage
configuration. 8. The dashboard displays the selected destination.

**Alternative Flows:** - If no writable volume is found, the system
explains that storage must be connected. - If the selected volume
becomes unavailable during configuration, the system rejects the
selection. - If the destination does not have sufficient capacity for a
requested upload, the upload is rejected or paused safely.

**Postcondition:** A valid storage destination is configured.

### UC-002: Pair a Mobile Device

**Primary Actor:** Server Owner and Mobile User

**Preconditions:** - MIRA is running and the embedded API is available. - The mobile device can
reach the server. - The owner is authorized to add devices.

**Main Flow:** 1. The owner selects Add Device. 2. The server generates
a time-limited pairing code or QR code. 3. The mobile user opens
MIRA. 4. The mobile user scans the QR code or enters the pairing
code. 5. The server validates the pairing request. 6. The server
registers the device. 7. The mobile application securely stores its
credential. 8. Both applications display pairing success.

**Alternative Flows:** - Expired pairing codes are rejected. - Used or
invalid pairing codes are rejected. - The owner may cancel the pairing
session.

**Postcondition:** The mobile device is registered and authorized.

### UC-003: Automatically Back Up a New Photo

**Primary Actor:** Mobile User

**Preconditions:** - Automatic photo backup is enabled. - The mobile
application has the necessary permissions. - The device is paired. - The
server and selected storage destination are available.

**Main Flow:** 1. The mobile device creates or receives a new eligible
photo. 2. The mobile application discovers the eligible media item when
the operating system permits discovery. 3. The application checks its
local backup records. 4. The application adds the unbacked item to the
upload queue. 5. The application checks server availability. 6. The
application uploads the file. 7. The server writes the file to temporary
storage. 8. The server verifies the file and finalizes it. 9. The server
records the file metadata and backup event. 10. The server confirms
completion. 11. The mobile application marks the item as backed up.

**Alternative Flows:** - If the server is unreachable, the file remains
queued. - If the storage volume is unavailable, the server reports a
storage error and the job remains pending or failed according to the
retry policy. - If transfer is interrupted, the upload resumes or
restarts safely. - If the content is already stored, the duplicate
policy is applied. - If permission is denied, the application informs
the user.

**Postcondition:** The file is safely stored and confirmed, or remains
pending without being incorrectly marked as backed up.

### UC-004: Back Up While the Server Is Offline

**Primary Actor:** Mobile User

**Preconditions:** - Automatic backup is enabled. - The device is
paired. - The server is not reachable.

**Main Flow:** 1. The mobile application discovers an eligible file. 2.
The application adds it to the persistent upload queue. 3. The
application attempts a connection check. 4. The connection check fails.
5. The application displays a server-unavailable message. 6. The
application retains the queued file information. 7. The application
retries when connectivity and background execution permit. 8. Once the
server is reachable, the upload proceeds.

**Postcondition:** The file remains pending until successful upload.

### UC-005: Restore a Backed-Up File

**Primary Actor:** Mobile User

**Preconditions:** - The mobile device is authorized. - The server is
reachable. - The requested file exists.

**Main Flow:** 1. The user opens the backup library. 2. The user
searches or browses for a file. 3. The user selects the file. 4. The
application requests a download. 5. The server verifies authorization
and file availability. 6. The server transfers the file. 7. The mobile
application saves or shares the file using supported operating-system
facilities. 8. The application displays the result.

**Postcondition:** The file is restored or made available to the user.

### UC-006: Handle External Drive Disconnection

**Primary Actor:** Server

**Preconditions:** - A storage destination is configured. - The server
is running.

**Main Flow:** 1. The external drive is disconnected. 2. The server
detects that the configured volume is unavailable. 3. The server changes
storage status to Unavailable. 4. New file finalization is paused or
rejected. 5. The dashboard displays a storage warning. 6. Pending mobile
uploads remain queued or receive a retryable error. 7. The drive is
reconnected. 8. The server validates the volume identity and
destination. 9. The server marks storage available. 10. Eligible uploads
resume.

**Postcondition:** No upload is silently redirected to an unintended
drive.

------------------------------------------------------------------------

## 9. API Requirements

The following endpoints are a proposed initial API contract. Exact
request and response models will be finalized during implementation.

  --------------------------------------------------------------------------------------------------
  Method                  Endpoint                                           Purpose
  ----------------------- -------------------------------------------------- -----------------------
  GET                     `/api/v1/health`                                   Check server health and
                                                                             reachability.

  GET                     `/api/v1/server/status`                            Retrieve server and
                                                                             storage status.

  GET                     `/api/v1/storage/volumes`                          List detected storage
                                                                             volumes.

  GET                     `/api/v1/storage/destination`                      Retrieve the configured
                                                                             destination.

  PUT                     `/api/v1/storage/destination`                      Configure the storage
                                                                             destination.

  POST                    `/api/v1/devices/pairing`                          Create a pairing
                                                                             session.

  POST                    `/api/v1/devices/pairing/complete`                 Complete device
                                                                             pairing.

  GET                     `/api/v1/devices`                                  List registered devices
                                                                             for the owner.

  DELETE                  `/api/v1/devices/{deviceId}`                       Revoke a device.

  POST                    `/api/v1/uploads`                                  Create an upload
                                                                             session.

  PUT                     `/api/v1/uploads/{uploadId}/chunks/{chunkIndex}`   Upload a chunk.

  GET                     `/api/v1/uploads/{uploadId}`                       Retrieve upload-session
                                                                             status.

  POST                    `/api/v1/uploads/{uploadId}/complete`              Verify and finalize an
                                                                             upload.

  DELETE                  `/api/v1/uploads/{uploadId}`                       Cancel an eligible
                                                                             upload session.

  GET                     `/api/v1/files`                                    List stored files with
                                                                             pagination and filters.

  GET                     `/api/v1/files/{fileId}`                           Retrieve file metadata.

  GET                     `/api/v1/files/{fileId}/download`                  Download a stored file.

  GET                     `/api/v1/backup/history`                           Retrieve backup
                                                                             history.
  --------------------------------------------------------------------------------------------------

### 9.1 API Design Rules

-   All production endpoints shall use HTTPS.
-   Protected endpoints shall require valid authentication.
-   Device-specific operations shall enforce device authorization.
-   File uploads shall use bounded request sizes and streaming or
    chunked processing.
-   Upload creation and completion shall use unique upload identifiers.
-   The API shall return consistent error response structures.
-   The API shall use pagination for potentially large collections.
-   API versions shall be included in route paths.
-   Health endpoints shall not disclose secrets or unnecessary internal
    information.
-   Administrative endpoints shall not be available to ordinary
    mobile-device credentials.

------------------------------------------------------------------------

## 10. Error Handling Requirements

  -----------------------------------------------------------------------
  Error Code / Condition  Description             Expected System
                                                  Behavior
  ----------------------- ----------------------- -----------------------
  SERVER_UNREACHABLE      Mobile client cannot    Show offline status and
                          reach the Windows       retain pending jobs.
                          server.                 

  STORAGE_UNAVAILABLE     Selected storage volume Pause or reject writes
                          is disconnected or      and notify the owner.
                          inaccessible.           

  STORAGE_FULL            Insufficient storage    Reject or pause upload
                          capacity.               safely; do not mark it
                                                  completed.

  DEVICE_UNAUTHORIZED     Device is not           Reject protected
                          registered or has been  request and require
                          revoked.                owner action.

  PAIRING_EXPIRED         Pairing session has     Require a new pairing
                          expired.                session.

  UPLOAD_INTERRUPTED      Transfer stopped before Preserve resumable
                          completion.             state when valid;
                                                  otherwise safely
                                                  restart.

  FILE_HASH_MISMATCH      Received file does not  Do not finalize the
                          match expected hash.    file; report an
                                                  integrity failure.

  FILE_NOT_FOUND          Requested stored file   Return a controlled
                          does not exist.         not-found response.

  PERMISSION_DENIED       Mobile application      Explain the required
                          lacks required OS       permission and how to
                          permission.             enable it.

  INVALID_FILE            File metadata or upload Reject the request and
                          request is invalid.     record a safe
                                                  diagnostic event.

  SERVER_INTERNAL_ERROR   Unexpected server-side  Return a generic error
                          failure.                and record diagnostic
                                                  details securely.
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 11. Backup and Recovery Strategy

### 11.1 Upload Safety

The system shall use a safe upload lifecycle:

1.  Create an upload session.
2.  Receive file data into a temporary location.
3.  Track received data and validate chunk information.
4.  Verify expected file size and cryptographic hash.
5.  Finalize the file into its permanent storage location.
6.  Persist the final metadata and backup record.
7.  Return a successful completion response.

The implementation must account for failures between file finalization
and database updates. Recovery procedures shall reconcile temporary
files, finalized files, and database records without incorrectly
reporting success.

### 11.2 Metadata Database Backup

-   The system should provide a metadata database backup function.
-   A database backup should not be written only to the same physical
    drive as the primary database.
-   The owner should be able to configure a separate backup location.
-   Database recovery procedures shall be documented and tested.

### 11.3 Physical Storage Protection

The initial release uses a single selected drive and does not provide
hardware redundancy. The owner should maintain a second copy of
important data on another physical device or trusted backup destination.

MIRA is a backup application, but a single copy on one external
drive is still vulnerable to drive failure, theft, accidental damage,
and filesystem corruption.

------------------------------------------------------------------------

## 12. Acceptance Criteria

The initial release shall be considered acceptable when the following
conditions are demonstrated.

  -----------------------------------------------------------------------
  ID                                  Acceptance Criterion
  ----------------------------------- -----------------------------------
  AC-001                              The owner can copy the portable
                                      application folder to a supported
                                      Windows computer and launch
                                      MIRA.exe without a traditional
                                      installation process.

  AC-002                              MIRA opens in a native Windows
                                      desktop window and starts its API.
                                      Minimizing the window does not stop
                                      the API; choosing Exit stops it
                                      gracefully.

  AC-003                              The application can detect
                                      available Windows storage volumes
                                      and display their capacity.

  AC-004                              The owner can select a writable
                                      external drive as the storage
                                      destination.

  AC-005                              The server detects when the
                                      selected drive is disconnected.

  AC-006                              The server does not silently save
                                      files to the system drive when the
                                      selected drive is unavailable.

  AC-007                              An Android device can pair with the
                                      server using the approved pairing
                                      flow.

  AC-008                              An authorized Android device can
                                      upload a photo to the selected
                                      drive.

  AC-009                              The server verifies the uploaded
                                      file and records its metadata.

  AC-010                              A file is not marked as backed up
                                      before server confirmation.

  AC-011                              When the laptop is offline, the
                                      mobile application retains pending
                                      backup jobs.

  AC-012                              When the server becomes available,
                                      eligible pending uploads can
                                      resume.

  AC-013                              An interrupted upload does not
                                      appear as a completed backup.

  AC-014                              A revoked device cannot perform
                                      protected API operations.

  AC-015                              The user can browse and download an
                                      uploaded file.

  AC-016                              The system can handle a
                                      representative large-file upload
                                      without loading the entire file
                                      into application memory.

  AC-017                              The server and mobile applications
                                      communicate using HTTPS in the
                                      production configuration.

  AC-018                              The initial Android backup workflow
                                      is tested on supported devices.

  AC-019                              The iOS implementation is validated
                                      against the documented iOS
                                      background and permission
                                      limitations before release.

  AC-020                              The system provides understandable
                                      server, storage, permission, and
                                      upload error messages.
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 13. Proposed Development Phases

### Phase 1 --- Windows Server Foundation

**Goal:** Establish the portable Windows desktop application and its self-hosted API.

Deliverables:

-   WPF desktop application shell.
-   WebView2 integration for the React + TypeScript interface.
-   ASP.NET Core Web API hosted in-process using Kestrel.
-   Application-managed background processing (no Windows Service installation).
-   Self-contained Windows x64 publish profile and portable folder output.
-   Server health and status endpoints.
-   Windows drive discovery.
-   Storage destination configuration.
-   SQLite database and EF Core models.
-   Basic file upload endpoint.
-   Safe file writing and hash verification.
-   Initial Swagger documentation.
-   Basic server logging.

**Completion milestone:** A test client can upload a file to the Windows
server, and the file is stored on the selected external drive.

### Phase 2 --- Desktop Interface and Portable Packaging

**Goal:** Provide a usable native Windows window and a portable distribution package.

Deliverables:

-   WPF native desktop window.
-   Microsoft Edge WebView2 integration.
-   React and TypeScript dashboard hosted inside the desktop window.
-   Self-contained Windows x64 publish output.
-   Portable data-directory and configuration handling.
-   Server status monitoring.
-   Drive selection and capacity display.
-   Storage availability warnings.
-   Device pairing QR code.
-   Registered device management.
-   Upload history and basic statistics.

**Completion milestone:** The owner can launch MIRA from its copied application folder, configure and monitor it in a native Windows window, and connect mobile devices while the application is running.

### Phase 3 --- Android Mobile Application

**Goal:** Implement the first end-to-end automatic backup workflow.

Deliverables:

-   .NET MAUI Android application.
-   Device pairing.
-   Server connection settings.
-   Photo and video discovery.
-   Persistent upload queue.
-   Automatic upload scheduling.
-   Retry and resumable upload.
-   Backup status and history.
-   Manual file import.

**Completion milestone:** An Android device can automatically back up
eligible photos and videos to the Windows server, with pending uploads
retained while the server is offline.

### Phase 4 --- iOS Mobile Application

**Goal:** Extend backup functionality to iPhone.

Deliverables:

-   iOS application integration.
-   Photos framework access.
-   Files and sharing integration.
-   Supported background upload mechanism.
-   Persistent upload queue.
-   Permission and background-execution handling.
-   iOS-specific testing.

**Completion milestone:** An iPhone can back up eligible media and
user-selected files within the capabilities and restrictions of iOS.

### Phase 5 --- Secure Remote Access

**Goal:** Allow mobile devices to reach the Windows server outside the
home network.

Deliverables:

-   Private VPN or mesh-network integration guide.
-   Remote server address configuration.
-   Secure connectivity tests.
-   Connection monitoring.
-   Remote upload and recovery tests.

**Completion milestone:** An authorized mobile device can upload files
to the home server while connected through the configured private remote
network.

### Phase 6 --- Library and Advanced Management

**Goal:** Improve the system into a complete personal storage solution.

Potential deliverables:

-   Search and filtering.
-   Media previews and thumbnails.
-   File restoration.
-   Duplicate management.
-   Storage statistics.
-   Additional storage destinations.
-   Database backup and recovery tools.
-   Optional encryption at rest.
-   Improved diagnostics and maintenance.

**Completion milestone:** Users can manage, find, retrieve, and maintain
their personal backup library.

------------------------------------------------------------------------

## 14. Initial Release Priorities

The following scope is recommended to keep the first release achievable.

  Feature                           Initial Release
  --------------------------------- ----------------------
  Portable Windows desktop app      Required
  In-process ASP.NET Core API       Required
  Self-contained Windows x64 build Required
  Windows Service installation     Not required
  External drive detection          Required
  Storage destination selection     Required
  SQLite metadata database          Required
  Device pairing                    Required
  Android photo backup              Required
  Android video backup              Required
  Persistent mobile upload queue    Required
  Server offline handling           Required
  Upload integrity verification     Required
  Basic upload history              Required
  File download and restore         Required
  WPF + WebView2 desktop window     Required
  React + TypeScript interface      Required
  iOS photo backup                  Next major milestone
  iOS background backup             Next major milestone
  Remote VPN connectivity           Next major milestone
  Advanced gallery and previews     Later enhancement
  Multi-user accounts               Future consideration
  Multiple storage destinations     Future enhancement

------------------------------------------------------------------------

## 15. Risks and Mitigation

  -----------------------------------------------------------------------
  Risk                    Potential Impact        Mitigation
  ----------------------- ----------------------- -----------------------
  Laptop is powered off   Mobile backup cannot    Keep jobs queued and
  or asleep.              reach the server.       resume when the server
                                                  becomes reachable.

  External drive is       Files cannot be stored. Detect volume loss and
  disconnected.                                   pause writes without
                                                  fallback.

  External drive fails.   Backed-up files may be  Recommend a separate
                          lost.                   second backup copy and
                                                  provide recovery
                                                  guidance.

  iOS background          Backup may not happen   Use supported
  execution is limited.   immediately.            background transfer
                                                  mechanisms and
                                                  communicate realistic
                                                  expectations.

  Android battery         Backup may be delayed.  Use appropriate
  optimization delays                             background scheduling
  work.                                           and explain relevant
                                                  device settings.

  Home internet address   Remote access may fail  Use a private VPN or
  changes.                if configured           mesh networking
                          incorrectly.            solution.

  Unauthorized access to  Private files may be    Use HTTPS,
  the API.                exposed.                authentication, device
                                                  revocation,
                                                  authorization, and
                                                  protected networking.

  Database and file       Missing or incorrect    Use staged uploads,
  storage become          library records.        reconciliation, and
  inconsistent.                                   tested recovery
                                                  procedures.

  Storage fills up.       Uploads fail.           Monitor free space and
                                                  pause or reject uploads
                                                  safely.

  Duplicate filenames     Files may overwrite one Use unique storage
  occur.                  another.                identifiers and
                                                  content-based duplicate
                                                  detection.
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 16. Open Decisions for Detailed Design

The following decisions should be finalized before or during detailed
implementation:

1.  Whether the first mobile release will be Android-only or Android and
    iOS together.
2.  Final WPF window behavior, including whether an optional system-tray mode should be included.
3.  The minimum supported Windows, Android, and iOS versions.
4.  Whether the first release supports one storage destination or
    multiple destinations.
5.  The maximum permitted upload size and chunk size.
6.  The duplicate-content policy.
7.  Whether thumbnails and previews are generated by the server or
    mobile clients.
8.  The remote access solution and its setup requirements.
9.  Whether optional encryption at rest is included in the first
    production release.
10. The retention period for upload history and temporary upload data.
11. Whether multiple users require separate accounts and storage
    permissions.
12. The portable folder update strategy, including how application binaries are replaced while preserving the Data folder and user backups.

------------------------------------------------------------------------

## 17. Recommended Technology Stack

  -----------------------------------------------------------------------
  Layer                               Recommended Technology
  ----------------------------------- -----------------------------------
  Desktop Application Host            WPF (.NET 10, Windows x64)

  Embedded API Host                   ASP.NET Core Web API / Kestrel
                                      hosted in-process

  Desktop Web UI                      React + TypeScript hosted in
                                      Microsoft Edge WebView2

  Deployment                          Self-contained portable folder
                                      publish; no traditional installer
                                      and no Windows Service

  Mobile Application                  .NET MAUI

  Database                            SQLite

  ORM                                 Entity Framework Core

  API Documentation                   Swagger / OpenAPI

  Authentication                      Device pairing and token-based
                                      authentication

  Secure Credential Storage           Android Keystore and Apple Keychain
                                      through supported platform
                                      facilities

  File Integrity                      SHA-256

  File Storage                        Windows-mounted HDD / SSD

  Remote Connectivity                 Private VPN / mesh networking
                                      solution

  Automated Testing                   xUnit and appropriate
                                      integration-testing tools

  Source Control                      Git
  -----------------------------------------------------------------------

------------------------------------------------------------------------

## 18. Conclusion

MIRA (Memory Intelligence and Retrieval Assistant) is a self-hosted personal cloud storage and automatic backup system designed to give users control over their files and storage capacity.

Unlike conventional cloud storage systems, MIRA uses a Windows
computer as its central server and a user-selected internal or external
drive as the physical storage destination. Android and iOS devices
connect to this server to upload, manage, and restore files.

The system's most important reliability principle is that **a file must
never be considered backed up until the server has completely received,
stored, and verified it**. If the server or storage destination is
unavailable, pending backup jobs must remain safely queued on the mobile
device.

Development should begin with the Windows storage server, drive
detection, safe upload processing, and metadata management. Mobile
backup functionality should be built on top of that verified foundation.

The initial objective is to deliver a reliable Android-to-Windows backup
workflow, then expand to iOS, secure remote access, and advanced
personal cloud storage capabilities.
