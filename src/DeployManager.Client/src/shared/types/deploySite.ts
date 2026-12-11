export interface DeploySite {
  id: string
  code: string
  name: string
  environmentId: string
  environmentName: string
  targetType: string
  rootPath: string
  publicUrl: string | null
  username: string | null
  serverAddress: string | null
  appPoolName: string | null
  winRmPort: number | null
  useSsl: boolean
  isActive: boolean
  createdAt: string
  updatedAt: string | null
}

export interface CreateDeploySiteRequest {
  code: string
  name: string
  environmentId: string
  targetType: string
  rootPath: string
  publicUrl?: string
  username?: string
  password?: string
  serverAddress?: string
  appPoolName?: string
  winRmPort?: number
  useSsl?: boolean
}

export interface UpdateDeploySiteRequest extends CreateDeploySiteRequest {
  id: string
  isActive: boolean
}
