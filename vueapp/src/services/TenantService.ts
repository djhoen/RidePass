import axios from 'axios'

export class TenantService {
    private apiUrl: string

    constructor() {
        this.apiUrl = import.meta.env.VITE_API_ENDPOINT ?? ''
    }

    async getBranding() {
        return axios.get(`${this.apiUrl}/Tenant/Branding`)
    }

    async updateSettings(req: { timezone: string; requireReservationForPasses: boolean; requireEmergencyContact: boolean; allowEventSubscriptions: boolean; requireIdAtCheckin: boolean; requireIdForWristband: boolean; seasonPassAdmissionTypeId: number; birthdateVerifyMode?: 'off' | 'prompt' | 'required'; birthdateVerifyValidDays?: number; riderPhotoMode?: 'off' | 'prompt' | 'required'; refundsAdminOnly?: boolean; lessonRebookOnly?: boolean; lessonChangeCutoffHours?: number; kioskHeightWeightMode?: 'off' | 'optional' | 'required' }) {
        return axios.put(`${this.apiUrl}/Tenant`, req)
    }

    async updateGiftCardSettings(req: { enabled: boolean; minCents: number; maxCents: number }) {
        return axios.put(`${this.apiUrl}/Tenant/GiftCardSettings`, req)
    }

    // Where and when staff may run money-moving actions. mode 0 = off, 1 = enforce.
    // Empty allowedCidrs / null hours mean that constraint is not applied.
    async updateStaffAccessPolicy(req: {
        mode: number
        allowedCidrs: string[]
        hoursStart: string | null
        hoursEnd: string | null
        alertsEnabled: boolean
        alertRefundCents: number
    }) {
        return axios.put(`${this.apiUrl}/Tenant/StaffAccessPolicy`, req)
    }

    /** The address the caller is coming from, so an admin can allowlist the track accurately. */
    async getMyIpAddress() {
        return axios.get<{ data: { ipAddress: string | null } }>(`${this.apiUrl}/Tenant/MyIpAddress`)
    }


    async updateShopNotifications(req: {
        readyNotifyEmail: boolean; readyNotifySms: boolean; serviceReminderDays: number
    }) {
        return axios.put(`${this.apiUrl}/Tenant/ShopNotifications`, req)
    }

    // Rentals -> Settings: who funds the service fee. riderPaidBps 10000 = renter pays all,
    // 0 = the track absorbs it. The RATE is the tenant service charge and is not set here.
    // rentalInsurance* fields configure the optional damage-protection waiver: enabled toggles it,
    // label is the customer-facing name, bps is the rate (in basis points) of the rental value.
    async updateRentalSettings(req: {
        riderPaidBps: number
        taxBps: number | null
        serviceChargeTaxable: boolean
        rentalInsuranceEnabled?: boolean
        rentalInsuranceLabel?: string
        rentalInsuranceBps?: number
    }) {
        return axios.put(`${this.apiUrl}/Tenant/RentalSettings`, req)
    }

    /** Enable, kind and value travel together: on-with-no-value is a switch that does nothing. */
    async updateSeasonPassDiscount(req: {
        enabled: boolean; kind: string; value: number
        appliesConcession: boolean; appliesRetail: boolean; appliesRental: boolean
    }) {
        return axios.put(`${this.apiUrl}/Tenant/SeasonPassDiscount`, req)
    }

    // Bike shop -> Settings: who funds the platform service fee on a retail sale.
    // buyerPaidBps 10000 = the customer pays it as a line on their total, 0 = the shop absorbs it.
    // As with rentals the RATE is the tenant service charge and is not set here.
    async updateShopServiceCharge(req: { buyerPaidBps: number; taxServiceCharge: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/ShopServiceCharge`, req)
    }

    async updateShopSupplyFee(req: { bps: number; capCents: number | null; label: string }) {
        return axios.put(`${this.apiUrl}/Tenant/ShopSupplyFee`, req)
    }

    // Default shop labor rate in cents/hour; null clears it.
    async updateShopLaborRate(req: { rateCents: number | null }) {
        return axios.put(`${this.apiUrl}/Tenant/ShopLaborRate`, req)
    }

    async updateExtrasEnabled(req: { enabled: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/ExtrasEnabled`, req)
    }

    async updateSeasonPassesEnabled(req: { enabled: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/SeasonPassesEnabled`, req)
    }

    async updateBikeShopEnabled(req: { enabled: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/BikeShopEnabled`, req)
    }

    async updateWristbandsEnabled(req: { enabled: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/WristbandsEnabled`, req)
    }

    /** A pass check-in completes only with a wristband (Script0312). */
    async updateWristbandRequiredAtCheckin(req: { required: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/WristbandRequiredAtCheckin`, req)
    }

    async updateTracksideExportEnabled(req: { enabled: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/TracksideExportEnabled`, req)
    }

    async updateConcessionsEnabled(req: { enabled: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/ConcessionsEnabled`, req)
    }

    async updateBlogEnabled(req: { enabled: boolean }) {
        return axios.put(`${this.apiUrl}/Tenant/BlogEnabled`, req)
    }

    // waitlistEnabled is deliberately not here: the waitlist is switched on in Super Admin, and the
    // API rejects the flag on this endpoint.
    async updateCancellationPolicy(req: {
        allowSelfCancel: boolean
        waitlistConfirmWindowMinutes: number
    }) {
        return axios.put(`${this.apiUrl}/Tenant/CancellationPolicy`, req)
    }

    async updateGateLabels(req: { riderGateLabel: string | null; spectatorGateLabel: string | null }) {
        return axios.put(`${this.apiUrl}/Tenant/GateLabels`, req)
    }

    async updateLocation(req: {
        shippingName: string | null
        addressLine: string | null
        city: string | null
        region: string | null
        postalCode: string | null
        country: string | null
        latitude: number | null
        longitude: number | null
    }) {
        return axios.put(`${this.apiUrl}/Tenant/Location`, req)
    }

    async updateBranding(req: {
        primaryColor: string
        secondaryColor: string
        accentColor: string
        tagline: string | null
        themeMode: 'light' | 'dark'
        navBarColor: string | null
        navBarTextColor: string | null
    }) {
        return axios.put(`${this.apiUrl}/Tenant/Branding`, req)
    }

    async uploadBrandingImage(kind: 'logo' | 'favicon' | 'hero' | 'secondaryHero' | 'benefits', file: File) {
        const form = new FormData()
        form.append('file', file)
        return axios.post(`${this.apiUrl}/Tenant/Branding/Image/${kind}`, form, {
            headers: { 'Content-Type': 'multipart/form-data' },
        })
    }

    async deleteBrandingImage(kind: 'logo' | 'favicon' | 'hero' | 'secondaryHero' | 'benefits') {
        return axios.delete(`${this.apiUrl}/Tenant/Branding/Image/${kind}`)
    }

    async startStripeConnectOnboarding() {
        return axios.post(`${this.apiUrl}/Tenant/StripeConnect/Onboard`)
    }

    async refreshStripeConnectStatus() {
        return axios.post(`${this.apiUrl}/Tenant/StripeConnect/Refresh`)
    }

    async testStripeConnect() {
        return axios.post(`${this.apiUrl}/Tenant/StripeConnect/Test`)
    }

    // Finix card payments: status, hosted onboarding (start or continue), and a status refresh.
    async getFinixStatus() {
        return axios.get<{ data: FinixTenantStatus }>(`${this.apiUrl}/Tenant/Finix/Status`)
    }

    async startFinixOnboarding() {
        return axios.post<{ data: { url: string; expiresAt: string | null } }>(`${this.apiUrl}/Tenant/Finix/Onboard`)
    }

    async refreshFinixStatus() {
        return axios.post<{ data: FinixTenantStatus }>(`${this.apiUrl}/Tenant/Finix/Refresh`)
    }

    async updateHomeContent(req: {
        aboutHtml: string | null
        hoursJson: string | null
        homeNextUpTitle: string | null
        homeNextUpEventTypeIds: string[] | null
        homeBenefitsHtml: string | null
        homeSectionsJson: string | null
    }) {
        return axios.put(`${this.apiUrl}/Tenant/Home/Content`, req)
    }

    async updateDailyStatus(req: { open: boolean | null; message: string | null }) {
        return axios.put(`${this.apiUrl}/Tenant/Home/DailyStatus`, req)
    }

    async updateFooter(req: {
        contactEmail: string | null
        emailFromAddress: string | null
        phone: string | null
        socialFacebookUrl: string | null
        socialInstagramUrl: string | null
        socialTiktokUrl: string | null
        socialYoutubeUrl: string | null
        refundPolicyHtml: string | null
        marketingEmailFooterHtml: string | null
    }) {
        return axios.put(`${this.apiUrl}/Tenant/Home/Footer`, req)
    }

    async disconnectStripeConnect() {
        return axios.delete(`${this.apiUrl}/Tenant/StripeConnect`)
    }

    listGallery() {
        return axios.get<{ data: GalleryImage[] }>(`${this.apiUrl}/Tenant/Home/Gallery`)
    }

    async addGalleryImage(file: File, caption: string | null, sortOrder: number) {
        const form = new FormData()
        form.append('file', file)
        if (caption) form.append('caption', caption)
        form.append('sortOrder', String(sortOrder))
        return axios.post(`${this.apiUrl}/Tenant/Home/Gallery`, form, {
            headers: { 'Content-Type': 'multipart/form-data' },
        })
    }

    updateGalleryImage(id: string, body: { caption: string | null; sortOrder: number }) {
        return axios.put(`${this.apiUrl}/Tenant/Home/Gallery/${id}`, body)
    }

    deleteGalleryImage(id: string) {
        return axios.delete(`${this.apiUrl}/Tenant/Home/Gallery/${id}`)
    }
    reorderGallery(items: { id: string; sortOrder: number }[]) {
        return axios.post(`${this.apiUrl}/Tenant/Home/Gallery/Reorder`, { items })
    }

    listTrackGraphics() {
        return axios.get<{ data: TrackGraphic[] }>(`${this.apiUrl}/Tenant/Home/TrackGraphics`)
    }

    async addTrackGraphic(file: File, title: string | null, description: string | null, sortOrder: number) {
        const form = new FormData()
        form.append('file', file)
        if (title) form.append('title', title)
        if (description) form.append('description', description)
        form.append('sortOrder', String(sortOrder))
        return axios.post(`${this.apiUrl}/Tenant/Home/TrackGraphics`, form, {
            headers: { 'Content-Type': 'multipart/form-data' },
        })
    }

    updateTrackGraphic(id: string, body: { title: string | null; description: string | null; sortOrder: number }) {
        return axios.put(`${this.apiUrl}/Tenant/Home/TrackGraphics/${id}`, body)
    }

    deleteTrackGraphic(id: string) {
        return axios.delete(`${this.apiUrl}/Tenant/Home/TrackGraphics/${id}`)
    }
    reorderTrackGraphics(items: { id: string; sortOrder: number }[]) {
        return axios.post(`${this.apiUrl}/Tenant/Home/TrackGraphics/Reorder`, { items })
    }
}

export interface FinixTenantStatus {
    paymentProcessor: 'stripe' | 'finix'
    finixConfigured: boolean
    environment: 'sandbox' | 'live'
    merchantId: string | null
    onboardingState: string | null
    hasOnboardingForm: boolean
    canAcceptCards: boolean
    terminalsEnabled: boolean
    message: string
}

export interface GalleryImage {
    id: string
    tenantId: string
    imageUrl: string
    caption: string | null
    sortOrder: number
    createdAt: string
}

export interface TrackGraphic {
    id: string
    tenantId: string
    imageUrl: string
    title: string | null
    description: string | null
    sortOrder: number
    createdAt: string
}
